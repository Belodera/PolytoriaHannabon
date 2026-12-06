// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Services;
using Polytoria.Shared;
using Polytoria.Utils;
using Polytoria.Utils.Compression;
using System;
using System.Collections.Generic;
using static Polytoria.Datamodel.Services.NetworkService;

namespace Polytoria.Networking.Synchronizers;

[Internal, NoSync]
public partial class NetworkScriptSync : Instance
{
	internal NetworkService NetService = null!;

	private static readonly bool _useNetworkLog = false;
	private const int MaxScriptBatchBytes = 512 * 1024;
	// WebSocket peers have a 4 MiB outbound buffer. Keep every compressed RPC
	// comfortably below it so a single script cannot pin the reliable send queue.
	private const int MaxScriptRpcBytes = 3 * 1024 * 1024;

	static NetworkScriptSync()
	{
		if (Globals.IsInGDEditor) return;
		_useNetworkLog = OS.HasFeature("netlog");
	}

	public void SyncScriptsToPeer(int peerID)
	{
		NetworkedObject[] allNetObjs = NetService.GetNativeReplicationSet(peerID);
		List<NetBatchScriptData> data = [];

		foreach (NetworkedObject item in allNetObjs)
		{
			if (item is ClientScript || item is ModuleScript)
			{
				if (item is Datamodel.Script cs)
				{
					if (_useNetworkLog) { PT.Print($"[Net] [ScriptSync] Packing {cs.Name} source"); }
					try
					{
						cs.TryCompile();
					}
					catch (Exception ex)
					{
						RpcId(peerID, nameof(NetLogCompileError), ex.Message);
						continue;
					}
					if (cs.Bytecode is not { } bytecode) continue;
					data.Add(new() { NetID = cs.NetworkedObjectID, Bytecode = bytecode });
				}
			}
		}

		if (data.Count == 0)
		{
			if (!SendScriptBatch(peerID, [], true)) RejectOversizedScriptBatch(peerID);
			return;
		}

		List<NetBatchScriptData> batch = [];
		long batchBytes = 0;
		for (int index = 0; index < data.Count; index++)
		{
			NetBatchScriptData item = data[index];
			if (batch.Count != 0 && batchBytes + item.Bytecode.Length > MaxScriptBatchBytes)
			{
				if (!SendScriptBatch(peerID, batch, false))
				{
					RejectOversizedScriptBatch(peerID);
					return;
				}
				batch.Clear();
				batchBytes = 0;
			}
			batch.Add(item);
			batchBytes += item.Bytecode.Length;
		}
		if (!SendScriptBatch(peerID, batch, true)) RejectOversizedScriptBatch(peerID);
	}

	private bool SendScriptBatch(int peerID, List<NetBatchScriptData> batch, bool isLastBatch)
	{
		if (batch.Exists(item => item.Bytecode.Length > MaxScriptRpcBytes)) return false;
		byte[] rawData = ZstdCompressionUtils.Compress(SerializeUtils.Serialize<NetBatchScriptData[]>([.. batch]));
		if (rawData.Length > MaxScriptRpcBytes) return false;
		RpcId(peerID, nameof(NetRecvAllScripts), rawData, isLastBatch);
		return true;
	}

	private void RejectOversizedScriptBatch(int peerID)
	{
		NetService.DisconnectPeer(peerID,
			"A replicated script exceeds the supported network message size. Please contact the place owner.",
			NetworkService.DisconnectionCodeEnum.NetInstanceFailure);
	}


	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRecvAllScripts(byte[] rawBytes, bool isFirstInit)
	{
		NetBatchScriptData[] scriptsData;
		try
		{
			scriptsData = SerializeUtils.Deserialize<NetBatchScriptData[]>(ZstdCompressionUtils.Decompress(rawBytes)) ?? [];
		}
		catch (Exception ex)
		{
			PT.PrintErr("[ScriptSync] Failed to deserialize script batch: ", ex);
			return;
		}

		foreach (NetBatchScriptData item in scriptsData)
		{
			NetworkedObject? obj = NetService.Root.GetNetObjectFromID(item.NetID);

			if (obj != null && (obj is ClientScript || obj is ModuleScript))
			{
				if (obj is Datamodel.Script s)
				{
					if (_useNetworkLog) { PT.Print($"[Net] [ScriptSync] Recv {s.Name} source"); }
					s.Bytecode = item.Bytecode;
				}
			}
			else
			{
				GD.PushWarning("[ScriptSync] ", item.NetID, " not found");
			}
		}

		if (isFirstInit)
		{
			NetService.NetScriptSyncd();
		}
	}

	public void RequestSource(Datamodel.Script script)
	{
		RpcId(1, nameof(NetReqSource), script.NetworkedObjectID);
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetReqSource(string netID)
	{
		int r = RemoteSenderId;
		if (!NetService.TryConsumeScriptSourceRequest(r)) return;
		NetworkedObject? obj = NetService.Root.GetNetObjectFromID(netID);
		if (obj is Datamodel.Script script && script.ShouldReplicate && script is ClientScript or ModuleScript)
		{
			try
			{
				script.TryCompile();
			}
			catch (Exception ex)
			{
				RpcId(r, nameof(NetLogCompileError), ex.Message);
				return;
			}
			if (script.Bytecode is { } bytecode)
			{
				if (bytecode.Length > MaxScriptRpcBytes)
				{
					RejectOversizedScriptBatch(r);
					return;
				}
				RpcId(r, nameof(NetRecvSource), netID, bytecode);
			}
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRecvSource(string netID, byte[] byteCode)
	{
		NetworkedObject? obj = NetService.Root.GetNetObjectFromID(netID);
		if (obj != null && obj is ClientScript script)
		{
			script.Bytecode = byteCode;
			script.TryRun();
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetLogCompileError(string msg)
	{
		NetService.Root.ScriptService.Logger.DispatchLog(new() { Content = msg, LogType = Scripting.LogDispatcher.LogTypeEnum.Error });
	}
}
