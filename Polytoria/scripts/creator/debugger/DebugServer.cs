// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel.Creator;
using Polytoria.Debugger;
using Polytoria.Schemas.Debugger;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Polytoria.Creator.Debugger;

public class DebugServer
{
	private static readonly TimeSpan WorldServerAllocTimeout = TimeSpan.FromSeconds(30);
	public int Port { get; private set; } = 24111;
	private volatile bool _serverStarted;
	public bool ServerStarted { get => _serverStarted; private set => _serverStarted = value; }
	private TcpListener _server = null!;

	private readonly List<TcpClient> _tcpClients = [];
	private readonly Dictionary<TcpClient, ClientData> _clientToData = [];
	private readonly object _clientStateLock = new();

	private readonly Dictionary<string, TaskCompletionSource> _pendingServerInstance = [];
	private readonly object _pendingServerInstanceLock = new();
	private static readonly ConditionalWeakTable<TcpClient, SemaphoreSlim> ClientWriteLocks = new();

	public void Start()
	{
		if (ServerStarted) return;
		IPAddress localAddr = IPAddress.Parse("127.0.0.1");
		_server = new TcpListener(localAddr, Port);
		try
		{
			_server.Start();
		}
		catch (SocketException exception)
		{
			PT.PrintErr($"Could not start debugger listener at {localAddr}:{Port}: {exception.Message}");
			return;
		}
		ServerStarted = true;
		_ = Task.Run(ServerMainLoop);

		PT.Print($"-- Debug server started at {localAddr}:{Port} --");
	}

	private async Task ServerMainLoop()
	{
		try
		{
			while (ServerStarted)
			{
				TcpClient client = await _server.AcceptTcpClientAsync();
				PT.Print("Debug client connected");
				_ = HandleClient(client);
			}
		}
		catch (Exception exception)
		{
			if (ServerStarted)
				PT.PrintErr($"Debugger accept loop stopped: {exception.Message}");
		}
		finally
		{
			ServerStarted = false;
			_server.Stop();
		}
	}

	private async Task HandleClient(TcpClient client)
	{
		lock (_clientStateLock)
			_tcpClients.Add(client);
		try
		{
			NetworkStream stream = client.GetStream();

			while (ServerStarted)
			{
				byte[]? payload = await DebugMessageProtocol.ReadAsync(stream);
				if (payload == null)
				{
					break; // Client disconnected gracefully
				}

				IDebugMessage? msg = SerializeUtils.Deserialize<IDebugMessage>(payload);
				if (msg != null)
				{
					try
					{
						await OnMessageRecv(client, msg);
					}
					catch (Exception ex)
					{
						PT.PrintErr(ex);
					}
				}
			}
		}
		catch (Exception exception)
		{
			PT.PrintErr($"Debugger client connection failed: {exception.Message}");
		}
		finally
		{
			client.Close();
			PT.Print("Debug client disconnected");
			ClientData data = default;
			bool hadClientData;
			lock (_clientStateLock)
			{
				hadClientData = _clientToData.Remove(client, out data);
				_tcpClients.Remove(client);
			}
			if (hadClientData)
			{
				// Cleanup local test process
				PT.CallOnMainThread(() => CreatorService.Singleton.LocalTestProcesses.RemoveAll(processID => processID == data.ProcessID));
			}
		}
	}

	private async Task OnMessageRecv(TcpClient from, IDebugMessage msg)
	{
		if (msg is MessageClientData data)
		{
			ClientData clientData = new()
			{
				DebugID = data.DebugID,
				ProcessID = data.ProcessID,
			};
			lock (_clientStateLock)
				_clientToData[from] = clientData;

			if (data.ProcessID != 0)
			{
				PT.CallOnMainThread(() =>
				{
					if (!CreatorService.Singleton.LocalTestProcesses.Contains(data.ProcessID))
						CreatorService.Singleton.LocalTestProcesses.Add(data.ProcessID);
				});
			}
		}
		else if (msg is MessageLogDispatch log)
		{
			PT.DispatchLog(new() { Content = log.Content, LogFrom = log.LogFrom, LogType = log.LogType });
		}
		else if (msg is MessageNewServerRequest req)
		{
			if (TryGetClientData(from, out ClientData cdata))
			{
				if (!CreatorService.TryGetLocalTestSession(cdata.DebugID, out CreatorSession? session) || session == null)
					throw new InvalidOperationException("The local test session is no longer available.");
				PT.Print("Server start request: ", req.WorldPath);
				string worldPath = req.WorldPath;
				string originPlacePath = worldPath;

				// Fix .poly extension
				if (!worldPath.EndsWith(".poly")) worldPath += ".poly";

				// call on main thread
				PT.CallOnMainThread(async () =>
				{
					try
					{
						int port = GD.RandRange(20000, 30000);

						TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
						lock (_pendingServerInstanceLock)
							_pendingServerInstance.Add(cdata.DebugID, tcs);
						try
						{
							await CreatorService.Singleton.StartLocalTestOnEntry(session.ProjectFolderPath, worldPath, cdata.DebugID, port, true);

							PT.Print($"Awaiting server start.. ({worldPath})");
							await tcs.Task.WaitAsync(WorldServerAllocTimeout);
							PT.Print("New server started!");

							await SendMessage(from, new MessageNewServerResponse() { WorldPath = originPlacePath, Address = "127.0.0.1", Port = port, DebugID = cdata.DebugID });
						}
						finally
						{
							lock (_pendingServerInstanceLock)
							{
								if (_pendingServerInstance.TryGetValue(cdata.DebugID, out TaskCompletionSource? current)
									&& ReferenceEquals(current, tcs))
									_pendingServerInstance.Remove(cdata.DebugID);
							}
						}
					}
					catch (Exception ex)
					{
						OS.Alert(ex.Message);
					}
				});
			}
			else
			{
				PT.PrintErr("World join failure: no client data");
			}
		}
		else if (msg is MessageServerReady serverReady)
		{
			if (TryGetClientData(from, out ClientData cdata))
			{
				TaskCompletionSource? tcs;
				lock (_pendingServerInstanceLock)
					_pendingServerInstance.TryGetValue(cdata.DebugID, out tcs);
				if (tcs != null)
				{
					PT.Print("Server start resolved");
					tcs.TrySetResult();
				}
			}
		}
	}

	public async void BroadcastMessage(IDebugMessage msg)
	{
		byte[] data = SerializeUtils.Serialize(msg);
		TcpClient[] clients;
		lock (_clientStateLock)
			clients = [.. _tcpClients];
		foreach (TcpClient client in clients)
		{
			try { await SendMessage(client, data); }
			catch (Exception exception) { PT.PrintErr($"Debugger broadcast failed: {exception.Message}"); }
		}
	}

	private bool TryGetClientData(TcpClient client, out ClientData data)
	{
		lock (_clientStateLock)
			return _clientToData.TryGetValue(client, out data);
	}

	private static Task SendMessage(TcpClient client, IDebugMessage msg) =>
		SendMessage(client, SerializeUtils.Serialize(msg));

	private static async Task SendMessage(TcpClient client, byte[] data)
	{
		NetworkStream stream = client.GetStream();
		SemaphoreSlim writeLock = ClientWriteLocks.GetValue(client, static _ => new SemaphoreSlim(1, 1));
		await DebugMessageProtocol.WriteAsync(stream, data, writeLock);
	}

	public void SendTerminateProgram()
	{
		BroadcastMessage(new MessageShutdown());
	}

	private struct ClientData
	{
		public string DebugID;
		public int ProcessID;
	}
}
