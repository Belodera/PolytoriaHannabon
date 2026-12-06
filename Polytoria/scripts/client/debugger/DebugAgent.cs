// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel;
using Polytoria.Debugger;
using Polytoria.Networking.Synchronizers;
using Polytoria.Schemas.Debugger;
using Polytoria.Scripting;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Polytoria.Client.Debugger;

public class DebugAgent
{
	internal const int MaxPendingServerRequests = 64;
	public bool ClientStarted { get; private set; } = false;
	private TcpClient _client = null!;
	private NetworkStream _stream = null!;
	private readonly SemaphoreSlim _sendLock = new(1, 1);
	private readonly object _pendingServerInstanceLock = new();
	private readonly List<KeyValuePair<string, TaskCompletionSource<MessageNewServerResponse>>> _pendingServerInstance = [];

	private string _address = "";

	public async Task Start(string addresss, int port, string? debugID = null)
	{
		if (ClientStarted) return;

		_address = addresss;
		TcpClient client = new();
		try
		{
			await client.ConnectAsync(addresss, port);
		}
		catch
		{
			client.Dispose();
			throw;
		}
		_client = client;
		_stream = client.GetStream();
		ClientStarted = true;

		_ = ReceiveMessages(client, _stream);

		// Init messages
		int procId = Globals.IsMobileBuild ? 0 : OS.GetProcessId();

		if (debugID != null)
		{
			PT.Print("Reporting debug ID: ", debugID);
			await SendMessage(new MessageClientData() { DebugID = debugID, ProcessID = procId });
		}
		else
		{
			PT.Print("No debug ID attached");
			await SendMessage(new MessageClientData() { ProcessID = procId });
		}

		PT.PrintV($"-- Connected to debug server --");
	}

	private async Task ReceiveMessages(TcpClient client, NetworkStream stream)
	{
		while (true)
		{
			byte[]? payload;
			try
			{
				payload = await DebugMessageProtocol.ReadAsync(stream);
			}
			catch (Exception e)
			{
				PT.PrintErrV(e);
				PT.PrintErrV($"Receive error: {e.Message}");
				break;
			}

			if (payload == null)
			{
				PT.PrintV("Debug server closed connection");
				break;
			}

			try
			{
				IDebugMessage? msg = SerializeUtils.Deserialize<IDebugMessage>(payload);
				if (msg != null)
				{
					OnMessageRecv(msg);
				}
			}
			catch (Exception e)
			{
				PT.PrintErrV(e);
				PT.PrintErrV($"Receive error: {e.Message}");
			}
		}
		if (ReferenceEquals(_client, client))
		{
			ClientStarted = false;
			CompletePendingServerRequests(new EndOfStreamException("Debug server connection was lost."));
		}
		client.Close();
	}

	private void OnMessageRecv(IDebugMessage msg)
	{
		if (msg is MessageShutdown)
		{
			if (!Globals.IsMobileBuild)
			{
				Globals.Singleton.Quit();
			}
		}
		else if (Globals.IsMobileBuild)
		{
			if (msg is MessageLaunchWorld)
			{
				Node app = Globals.Singleton.SwitchEntry(Globals.AppEntryEnum.Client);
				if (app is ClientEntry ce)
				{
					ClientEntry.ClientEntryData entryData = new()
					{
						ConnectAddress = _address,
						TestIsServer = false,
						TestUserID = 1144
					};
					ce.Entry(entryData);
				}
			}
		}
		else if (msg is MessageNewServerResponse ns)
		{
			List<TaskCompletionSource<MessageNewServerResponse>> completions = [];
			lock (_pendingServerInstanceLock)
			{
				for (int i = _pendingServerInstance.Count - 1; i >= 0; i--)
				{
					KeyValuePair<string, TaskCompletionSource<MessageNewServerResponse>> pair = _pendingServerInstance[i];
					if (pair.Key != ns.WorldPath) continue;
					completions.Add(pair.Value);
					_pendingServerInstance.RemoveAt(i);
				}
			}
			foreach (TaskCompletionSource<MessageNewServerResponse> completion in completions)
				completion.TrySetResult(ns);
		}
		else if (msg is MessageObjPropChange pc)
		{
			if (World.Current == null) return;
			if (!World.Current.Network.IsServer) return;
			NetworkedObject? obj = World.Current.GetObjectFromID(pc.ObjectID);
			if (obj != null)
			{
				PropSyncProp? prop = PropSyncRegistry.GetProp(obj.GetType(), pc.PropertyName);
				if (prop != null)
				{
					object? val = prop.Deserialize(pc.PropertyValue);

					// Call in main thread
					PT.CallOnMainThread(() =>
					{
						prop.SetValue(obj, val);
					});
				}
			}
		}
	}

	public async Task SendMessage(IDebugMessage msg)
	{
		if (!ClientStarted) return;
		byte[] data = SerializeUtils.Serialize(msg);
		try
		{
			await DebugMessageProtocol.WriteAsync(_stream, data, _sendLock);
		}
		catch (Exception ex)
		{
			PT.PrintErrV(ex.Message);
			ClientStarted = false;
			CompletePendingServerRequests(ex);
			_client.Close();
		}
	}

	public async Task SendServerReady()
	{
		await SendMessage(new MessageServerReady());
	}

	public async Task SendLogDispatch(LogDispatcher.LogData data)
	{
		await SendMessage(new MessageLogDispatch()
		{
			LogType = data.LogType,
			LogFrom = data.LogFrom,
			Content = data.Content
		});
	}

	public async Task<MessageNewServerResponse> CreateServerInstance(string toPath)
	{
		TaskCompletionSource<MessageNewServerResponse> request = new(TaskCreationOptions.RunContinuationsAsynchronously);
		if (!TryRegisterPendingServerRequest(toPath, request))
			throw new InvalidOperationException($"Debugger already has {MaxPendingServerRequests} pending server requests");
		try
		{
			if (!ClientStarted) throw new IOException("Debugger is not connected to the creator.");
			byte[] payload = SerializeUtils.Serialize(new MessageNewServerRequest() { WorldPath = toPath });
			await DebugMessageProtocol.WriteAsync(_stream, payload, _sendLock);
			return await request.Task.WaitAsync(TimeSpan.FromSeconds(35));
		}
		finally
		{
			lock (_pendingServerInstanceLock)
				_pendingServerInstance.RemoveAll(pair => ReferenceEquals(pair.Value, request));
		}
	}

	internal bool TryRegisterPendingServerRequest(string path, TaskCompletionSource<MessageNewServerResponse> request)
	{
		lock (_pendingServerInstanceLock)
		{
			if (_pendingServerInstance.Count >= MaxPendingServerRequests) return false;
			foreach (KeyValuePair<string, TaskCompletionSource<MessageNewServerResponse>> pending in _pendingServerInstance)
				if (string.Equals(pending.Key, path, StringComparison.Ordinal))
					return false;
			_pendingServerInstance.Add(new(path, request));
			return true;
		}
	}

	private void CompletePendingServerRequests(Exception exception)
	{
		TaskCompletionSource<MessageNewServerResponse>[] pending;
		lock (_pendingServerInstanceLock)
		{
			pending = _pendingServerInstance.ConvertAll(pair => pair.Value).ToArray();
			_pendingServerInstance.Clear();
		}
		foreach (TaskCompletionSource<MessageNewServerResponse> request in pending)
			request.TrySetException(exception);
	}
}
