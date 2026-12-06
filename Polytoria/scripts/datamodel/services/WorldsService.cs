// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Client;
using Polytoria.Datamodel.Data;
using Polytoria.Networking;
using Polytoria.Schemas.Debugger;
using Polytoria.Shared;
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Polytoria.Datamodel.Services;

[Static("Worlds")]
[ExplorerExclude]
[SaveIgnore]
public sealed partial class WorldsService : Instance
{
	private const string WorldAPINonServerMsg = "Worlds API can only be called on server";
	private readonly Dictionary<string, MessageNewServerResponse> _testServers = [];
	private bool _robloxCustomizedTeleportUI;

	[ScriptLegacyProperty("CustomizedTeleportUI")]
	public bool RobloxCustomizedTeleportUI
	{
		get => _robloxCustomizedTeleportUI;
		set => _robloxCustomizedTeleportUI = value;
	}

	[ScriptLegacyMethod("Teleport")]
	public Task RobloxTeleport(int placeID, Player? player = null)
	{
		player ??= Root.Players.LocalPlayer;
		return player == null ? Task.CompletedTask : JoinWorldAsync(player, placeID.ToString());
	}

	[ScriptLegacyMethod("TeleportToPlaceInstance")]
	public Task RobloxTeleportToPlaceInstance(int placeID, string instanceID, Player? player = null, string? spawnName = null, object? teleportData = null)
	{
		player ??= Root.Players.LocalPlayer;
		return player == null
			? Task.CompletedTask
			: RequestRobloxTeleport(player, placeID.ToString(), "place-instance", instanceID, spawnName);
	}

	[ScriptLegacyMethod("TeleportAsync")]
	public async Task RobloxTeleportAsync(int placeID, Player[] players, object? teleportOptions = null)
	{
		foreach (Player player in players)
			await RequestRobloxTeleport(player, placeID.ToString(), "party");
	}

	[ScriptLegacyMethod("TeleportToPrivateServer")]
	public async Task RobloxTeleportToPrivateServer(int placeID, string accessCode, Player[] players, string? spawnName = null, object? teleportData = null)
	{
		foreach (Player player in players)
			await RequestRobloxTeleport(player, placeID.ToString(), "private-server", accessCode, spawnName);
	}

	[ScriptMethod]
	public async Task<string?> NewServerAsync(string worldPath)
	{
		return await NewServerAsync(new NewServerRequestData() { WorldPath = worldPath });
	}

	[ScriptMethod]
	public async Task<string?> NewServerAsync(NewServerRequestData data)
	{
		EnsureServiceIsCurrent();
		if (!Root.Network.IsServer) throw new InvalidOperationException(WorldAPINonServerMsg);
		if (Root.IsLocalTest)
		{
			if (Root.Entry == null) throw new Exception("No client entry");
			if (Root.Entry.DebugAgent == null) throw new Exception("Debugger not attached, could not start new server");

			string newID = Guid.NewGuid().ToString();
			MessageNewServerResponse newServer = await Root.Entry.DebugAgent.CreateServerInstance(data.WorldPath);
			// The debugger can finish after this world/service was torn down. Do not
			// publish the returned instance key into a dead Worlds service.
			if (IsDeleted || Root.IsDeleted) return null;
			_testServers.Add(newID, newServer);
			return newID;
		}
		return null;
	}

	[ScriptMethod]
	public async Task JoinWorldAsync(Player plr, string to)
	{
		EnsureServiceIsCurrent();
		if (!Root.Network.IsServer) throw new InvalidOperationException(WorldAPINonServerMsg);
		if (!IsCurrentTeleportPlayer(Root, plr))
			throw new InvalidOperationException("Player disconnected before teleport.");
		if (plr.teleporting) throw new Exception("Player is already teleporting");
		if (Root.IsLocalTest)
		{
			plr.teleporting = true;
			try
			{
				if (Root.Entry == null) throw new Exception("No client entry");
				if (Root.Entry.DebugAgent == null) throw new Exception("Debugger not attached, could not start new server");

				MessageNewServerResponse newServer = await Root.Entry.DebugAgent.CreateServerInstance(to);
				if (IsDeleted || Root.IsDeleted || !IsCurrentTeleportPlayer(Root, plr))
				{
					plr.teleporting = false;
					return;
				}
				_ = TeleportPlayerToTest(plr, newServer);
			}
			catch
			{
				// This operation owns the latch on this exact Player object; clearing
				// it is safe even if the peer ID has since been recycled.
				plr.teleporting = false;
				throw;
			}
			return;
		}
		await RequestRobloxTeleport(plr, to, "place");
	}

	private Task RequestRobloxTeleport(Player player, string destination, string mode, string? instanceID = null, string? spawnName = null)
	{
		EnsureServiceIsCurrent();
		if (!Root.Network.IsServer) throw new InvalidOperationException(WorldAPINonServerMsg);
		if (!IsCurrentTeleportPlayer(Root, player))
			throw new InvalidOperationException("Player disconnected before teleport.");
		if (Root.Network.IsHannabonBrowserPeer(player.PeerID))
		{
			JsonObject payload = new()
			{
				["destination"] = destination,
				["mode"] = mode,
				["customizedUi"] = RobloxCustomizedTeleportUI
			};
			if (!string.IsNullOrWhiteSpace(instanceID)) payload["instanceId"] = instanceID;
			if (!string.IsNullOrWhiteSpace(spawnName)) payload["spawnName"] = spawnName;
			Root.Network.SendHannabonBrowserPlatformRequest(player, "teleport", payload);
			return Task.CompletedTask;
		}
		throw new InvalidOperationException("Production teleport requires a registered client platform adapter.");
	}

	[ScriptMethod]
	public async Task JoinWorldPartyAsync(Player[] plrs, string to)
	{
		EnsureServiceIsCurrent();
		if (!Root.Network.IsServer) throw new InvalidOperationException(WorldAPINonServerMsg);

		if (Root.IsLocalTest)
		{
			if (Root.Entry == null) throw new Exception("No client entry");
			if (Root.Entry.DebugAgent == null) throw new Exception("Debugger not attached, could not start new server");

			// Reserve the party before yielding. Otherwise overlapping calls can both
			// create a server and enqueue competing join RPCs for the same player.
			List<Player> reservedPlayers = [];
			HashSet<Player> seenPlayers = [];
			foreach (Player plr in plrs)
			{
				if (plr == null || !seenPlayers.Add(plr) || plr.teleporting
					|| !IsCurrentTeleportPlayer(Root, plr)) continue;
				plr.teleporting = true;
				reservedPlayers.Add(plr);
			}
			if (reservedPlayers.Count == 0) return;

			MessageNewServerResponse newServer;
			try
			{
				newServer = await Root.Entry.DebugAgent.CreateServerInstance(to);
			}
			catch
			{
				foreach (Player plr in reservedPlayers) plr.teleporting = false;
				throw;
			}

			if (IsDeleted || Root.IsDeleted)
			{
				foreach (Player plr in reservedPlayers) plr.teleporting = false;
				return;
			}

			foreach (Player plr in reservedPlayers)
			{
				if (!IsCurrentTeleportPlayer(Root, plr))
				{
					plr.teleporting = false;
					continue;
				}
				_ = TeleportPlayerToTest(plr, newServer);
			}
		}
	}

	[ScriptMethod]
	public async Task JoinPrivateAsync(Player plr, string accessID)
	{
		if (!Root.Network.IsServer) throw new InvalidOperationException(WorldAPINonServerMsg);

		if (Root.IsLocalTest)
		{
			if (_testServers.TryGetValue(accessID, out MessageNewServerResponse? res))
			{
				if (plr.teleporting) throw new Exception("Player is already teleporting");
				plr.teleporting = true;
				if (Root.IsLocalTest)
				{
					_ = TeleportPlayerToTest(plr, res);
				}
			}
			else
			{
				throw new InvalidOperationException($"Private instance {accessID} not found");
			}
		}
	}

	[ScriptMethod]
	public async Task JoinPrivatePartyAsync(Player[] players, string accessID)
	{
		if (!Root.Network.IsServer) throw new InvalidOperationException(WorldAPINonServerMsg);

		if (Root.IsLocalTest)
		{
			if (_testServers.TryGetValue(accessID, out MessageNewServerResponse? res))
			{
				foreach (Player plr in players)
				{
					if (plr.teleporting) continue;
					_ = TeleportPlayerToTest(plr, res);
				}
			}
			else
			{
				throw new InvalidOperationException($"Private instance {accessID} not found");
			}
		}
	}

	private async Task TeleportPlayerToTest(Player plr, MessageNewServerResponse newServer)
	{
		int peerID = plr.PeerID;
		if (IsDeleted || Root.IsDeleted || !IsCurrentTeleportPlayer(Root, plr)) return;
		plr.teleporting = true;
		RpcId(peerID, nameof(NetRecvJoinTestPlace), newServer.Address, newServer.Port, newServer.DebugID);

		// Disconnect the player
		await Globals.Singleton.WaitAsync(1);
		if (IsDeleted || Root.IsDeleted || plr.PeerID != peerID
			|| !IsCurrentTeleportPlayer(Root, plr)) return;
		Root.Network.DisconnectPeer(peerID, "Teleporting to other world", NetworkService.DisconnectionCodeEnum.Teleport);
	}

	private void EnsureServiceIsCurrent()
	{
		if (IsDeleted || Root.IsDeleted)
			throw new ObjectDisposedException(nameof(WorldsService));
	}

	internal static bool IsCurrentTeleportPlayer(World world, Player player) =>
		!world.IsDeleted && !player.IsDeleted && ReferenceEquals(player.Root, world)
		&& ReferenceEquals(world.Players.GetPlayerFromPeerID(player.PeerID), player)
		&& world.Network.IsCurrentPlayerSession(player);

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvJoinTestPlace(string address, int port, string debugID)
	{
		PT.Print("Teleporting to Test: ", address, ":", port);
		int userID = Root.Players.LocalPlayer.UserID;
		Node app = Globals.Singleton.SwitchEntry(Globals.AppEntryEnum.Client);
		if (app is ClientEntry ce)
		{
			ClientEntry.ClientEntryData entryData = new()
			{
				ConnectAddress = address,
				ConnectPort = port,
				TestIsServer = false,
				TestUserID = userID,
				TestDebugID = debugID
			};
			ce.Entry(entryData);
		}
	}
}
