// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using MemoryPack;
using Polytoria.Attributes;
#if CREATOR
using Polytoria.Creator.UI;
#endif
using Polytoria.Datamodel;
using Polytoria.Networking;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Collections.Generic;

namespace Polytoria.Scripting;

[Internal, NoSync]
public partial class LogDispatcher : NetworkedObject
{
	internal const int MaxLogHistoryEntries = 16384;
	internal const int MaxLogContentLength = 16384;
	private const int LogHistoryTrimBatch = MaxLogHistoryEntries / 4;
	private const int MaxServerLogSyncContentCharacters = 256 * 1024;
	private const int MaxServerLogSyncPayloadBytes = 3 * 1024 * 1024;
	public event Action<LogData>? NewLog;
	public event Action<LogData[]>? LogSynchronized;
	public List<LogData> ServerLogs = [];
	public List<LogData> Logs = [];

	public override void Init()
	{
		base.Init();
		if (Root != null)
		{
			if (Root.IsLoaded)
			{
				OnGameReady();
			}
			else
			{
				Root.Loaded.Once(OnGameReady);
			}
		}
	}

	private void OnGameReady()
	{
		if (!Root.Network.IsServer && Root.SessionType != World.SessionTypeEnum.Creator)
		{
			RpcId(1, nameof(NetReqServerLogs));
		}
	}

	public void LogInfo(Datamodel.Script from, string content)
	{
		content = BoundLogContent(content);
		PT.PrintV($"[Lua] {from.NetworkPath} {content}");
		DispatchLog(new()
		{
			ID = Guid.NewGuid().ToString(),
			LogType = LogTypeEnum.Info,
			Content = content,
			LogFrom = (from is ClientScript) ? LogFromEnum.Client : LogFromEnum.Server
		});
	}

	public void LogWarning(Datamodel.Script from, string content)
	{
		content = BoundLogContent(content);
		PT.PrintV($"[Lua] {from.NetworkPath} {content}");
		DispatchLog(new()
		{
			ID = Guid.NewGuid().ToString(),
			LogType = LogTypeEnum.Warning,
			Content = content,
			LogFrom = (from is ClientScript) ? LogFromEnum.Client : LogFromEnum.Server
		});
	}

	public void LogError(Datamodel.Script from, string content)
	{
		content = BoundLogContent(content);
		from.HasRuntimeError = true;
		from.RuntimeErrorCount++;
		if (from.FirstRuntimeError.Length == 0)
			from.FirstRuntimeError = content;
		from.LastRuntimeError = content;
		PT.PrintErrV($"[Lua] {from.NetworkPath} {content}");
		DispatchLog(new()
		{
			ID = Guid.NewGuid().ToString(),
			LogType = LogTypeEnum.Error,
			Content = content,
			LogFrom = (from is ClientScript) ? LogFromEnum.Client : LogFromEnum.Server
		});
		// Publish the same failure to the Roblox service facade, not a separate
		// game monitor. Defer so an error callback cannot mutate the failing VM.
		PT.CallOnMainThread(() => Root.ScriptService.RobloxError.Invoke(content, from.LuaPath, from));
	}

	internal async void DispatchLog(LogData data)
	{
		data.Content = BoundLogContent(data.Content);
		if (Root.Network.IsServer && Root.SessionType == World.SessionTypeEnum.Client)
		{
			// Explicitly set on server if is client/ from server
			data.LogFrom = LogFromEnum.Server;
		}
		data.LoggedAt = DateTime.UtcNow;
		PT.CallOnMainThread(() =>
		{
			InvokeNewLog(data);
			if (Root.Network.IsServer)
			{
				foreach (Player plr in Root.Players.GetPlayers())
				{
					// If is creator or in beta program (beta gets the logs), or is solo test
					if (plr.IsCreator || plr.IsAdmin || Globals.IsBetaBuild || (Root.Entry != null && Root.Entry.IsSoloTest))
					{
						RpcId(plr.PeerID, nameof(NetRecvLog), SerializeUtils.Serialize(data));
					}
				}
			}
			// TODO: Turn this into an event instead? Maybe dispatch it to PT
#if CREATOR
			DebugConsole.Singleton?.NewLog(data);
#endif
		});
		if (Root.Entry?.DebugAgent != null)
		{
			await Root.Entry.DebugAgent.SendLogDispatch(data);
		}
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvLog(byte[] rawdata)
	{
		LogData? data = SerializeUtils.Deserialize<LogData>(rawdata);
		if (data != null)
		{
			data.Content = BoundLogContent(data.Content);
			InvokeNewLog(data);
		}
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetReqServerLogs()
	{
		int peerID = RemoteSenderId;
		if (!Root.Network.TryAcceptServerLogRequest(peerID)) return;
		List<LogData> snapshot = [];
		int contentCharacters = 0;
		for (int index = Logs.Count - 1; index >= 0; index--)
		{
			LogData item = Logs[index];
			int itemCharacters = item.Content?.Length ?? 0;
			if (contentCharacters + itemCharacters > MaxServerLogSyncContentCharacters) break;
			snapshot.Add(item);
			contentCharacters += itemCharacters;
		}
		snapshot.Reverse();
		byte[] raw = SerializeUtils.Serialize(snapshot.ToArray());
		if (raw.Length > MaxServerLogSyncPayloadBytes)
		{
			// Keep the largest recent tail that fits if unusually large metadata
			// pushes the character estimate over the WebSocket send-buffer budget.
			int low = 1;
			int high = snapshot.Count;
			byte[]? bestRaw = null;
			while (low <= high)
			{
				int count = low + (high - low) / 2;
				LogData[] candidate = new LogData[count];
				snapshot.CopyTo(snapshot.Count - count, candidate, 0, count);
				byte[] candidateRaw = SerializeUtils.Serialize(candidate);
				if (candidateRaw.Length <= MaxServerLogSyncPayloadBytes)
				{
					bestRaw = candidateRaw;
					low = count + 1;
				}
				else high = count - 1;
			}
			if (bestRaw == null) return;
			raw = bestRaw;
		}
		RpcId(peerID, nameof(NetRecvServerLogs), raw);
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRecvServerLogs(byte[] rawdata)
	{
		LogData[]? data = SerializeUtils.Deserialize<LogData[]>(rawdata);
		if (data != null)
		{
			int firstIndex = Math.Max(0, data.Length - MaxLogHistoryEntries);
			for (int i = firstIndex; i < data.Length; i++)
			{
				LogData? item = data[i];
				if (item is null) continue;
				item.Content = BoundLogContent(item.Content);
				RegisterLogItem(item);
			}

			LogSynchronized?.Invoke([.. Logs]);
		}
	}

	private void RegisterLogItem(LogData item)
	{
		// Clear loggedAt data if from server and receiver is client (time from sserver may be desynchronized with the client)
		if (item.LogFrom == LogFromEnum.Server && Root.SessionType == World.SessionTypeEnum.Client && Root.Network.IsProd)
		{
			item.LoggedAt = DateTime.UtcNow;
		}
		Logs.Add(item);
		TrimLogHistory(Logs);
		TrimLogHistory(ServerLogs);
	}

	internal static string BoundLogContent(string? content)
	{
		if (string.IsNullOrEmpty(content)) return "";
		if (content.Length <= MaxLogContentLength) return content;
		return content[..(MaxLogContentLength - 1)] + "…";
	}

	internal static void TrimLogHistory(List<LogData> history)
	{
		if (history.Count > MaxLogHistoryEntries)
			history.RemoveRange(0, Math.Min(history.Count, Math.Max(LogHistoryTrimBatch, history.Count - MaxLogHistoryEntries)));
	}

	private void InvokeNewLog(LogData item)
	{
		RegisterLogItem(item);
		NewLog?.Invoke(item);
	}

	[MemoryPackable]
	public partial class LogData
	{
		public LogTypeEnum LogType;
		public LogFromEnum LogFrom = LogFromEnum.None;
		public string ID = "";
		public string Content = "";
		public DateTime LoggedAt;

		public override int GetHashCode()
		{
			return ID.GetHashCode();
		}
	}

	public enum LogTypeEnum
	{
		Info,
		Error,
		Warning
	}

	public enum LogFromEnum
	{
		None,
		Client,
		Server,
		Addon
	}
}
