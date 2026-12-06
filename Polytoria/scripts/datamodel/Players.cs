// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Services;
using Polytoria.Networking;
using Polytoria.Scripting;
using System;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Static("Players")]
public sealed partial class Players : Instance
{
	private bool _playerCollisionEnabled = true;
	private bool _useServerAuthority = true;
	private bool _robloxCharacterAutoLoads = true;

	[Editable, ScriptLegacyProperty("CharacterAutoLoads")]
	public bool RobloxCharacterAutoLoads
	{
		get => _robloxCharacterAutoLoads;
		set { _robloxCharacterAutoLoads = value; OnPropertyChanged(); }
	}

	[ScriptProperty]
	public Player LocalPlayer { get; private set; } = null!;

	[Editable, ScriptProperty]
	public bool PlayerCollisionEnabled
	{
		get => _playerCollisionEnabled;
		set
		{
			_playerCollisionEnabled = value;
			OnPropertyChanged();
		}
	}

	[Editable]
	public bool UseServerAuthority
	{
		get => _useServerAuthority;
		set
		{
			_useServerAuthority = value;
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public PTSignal<Player> PlayerAdded { get; private set; } = new();

	[ScriptProperty]
	public PTSignal<Player> PlayerRemoved { get; private set; } = new();

	[ScriptLegacyProperty("PlayerRemoving")]
	public PTSignal<Player> RobloxPlayerRemoving => PlayerRemoved;

	[ScriptProperty]
	public int PlayersCount
	{
		get
		{
			int count = 0;
			foreach (Instance child in Children)
				if (child is Player player && player.IsReady) count++;
			return count;
		}
	}

	/// <summary>
	/// Get current player count including connecting
	/// </summary>
	public int AbsolutePlayersCount
	{
		get
		{
			int count = 0;
			foreach (Instance child in Children)
				if (child is Player) count++;
			return count;
		}
	}

	internal readonly Dictionary<int, Player> PeerIDToPlayer = [];
	public readonly Dictionary<int, Player> _idToPlayer = [];

	/// <summary>
	/// Get Player from Peer ID. This should only be called on server, as peer is not guaranteed to be available on clients. 
	/// </summary>
	/// <param name="peerID"></param>
	/// <returns></returns>
	internal Player? GetPlayerFromPeerID(int peerID)
	{
		if (PeerIDToPlayer.TryGetValue(peerID, out Player? player)) return player;
		return null;
	}

	internal int[] GetPlayerIDArray()
	{
		List<int> ids = [];

		foreach (Instance n in Children)
		{
			if (n is Player plr)
			{
				ids.Add(plr.UserID);
			}
		}

		return [.. ids];
	}

	[ScriptMethod]
	public Player[] GetPlayers()
	{
		List<Player> plrs = [];

		foreach (Instance n in Children)
		{
			if (n is Player plr && plr.IsReady)
			{
				plrs.Add(plr);
			}
		}

		return [.. plrs];
	}

	[ScriptMethod]
	public Player? GetPlayer(string username)
	{
        return LatestPlayerNamed(username);
	}

	[ScriptMethod, ScriptLegacyMethod("GetPlayerByUserId")]
	public Player? GetPlayerByID(int userID)
	{
        return LatestPlayerByUserID(userID);
	}

	[ScriptLegacyMethod("GetPlayerFromCharacter")]
	public Player? RobloxGetPlayerFromCharacter(Instance character)
	{
		if (character == null || character.IsDeleted || Root is not { } world
			|| !ReferenceEquals(world.Players, this) || !ReferenceEquals(character.Root, world)) return null;
		foreach (Instance child in Children)
			if (child is Player { IsDeleted: false, IsReady: true } player
				&& ReferenceEquals(player.Parent, this) && ReferenceEquals(player.Root, world)
				&& ReferenceEquals(player.Character, character)) return player;
		return null;
	}

	[ScriptLegacyMethod("players")]
	public Player[] RobloxPlayers() => GetPlayers();

	internal void InvokePlayerAdded(Player player)
	{
        string token = PlayerLifecycleToken(player);
        var previous = _localLifecyclePlayer;
        _localLifecyclePlayer = player;
        try { Rpc(nameof(OnPlayerAdded), token); }
        finally { _localLifecyclePlayer = previous; }
	}

	internal void InvokePlayerRemoved(Player player)
	{
        // Capture the token before removing the member (including 2 -> 1).
        string token = PlayerLifecycleToken(player);
        var previous = _localLifecyclePlayer;
        _localLifecyclePlayer = player;
        try { Rpc(nameof(OnPlayerRemoved), token); }
        finally { _localLifecyclePlayer = previous; }
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable, CallLocal = true)]
	private void OnPlayerAdded(string username)
	{
        Player? plr = ResolvePlayerLifecycleToken(username);

		if (plr != null)
		{
            AddPlayerSession(plr);
		}
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable, CallLocal = true)]
	private void OnPlayerRemoved(string username)
	{
        Player? plr = ResolvePlayerLifecycleToken(username);

		if (plr != null)
		{
            RemovePlayerSession(plr);
		}
	}

	// Request Localplayer from the server
	internal void ReqLocalPlayer()
	{
		RpcId(1, nameof(NetReqLocalPlayer));
	}

	[NetRpc(AuthorityMode.Any, CallLocal = false, TransferMode = TransferMode.Reliable)]
	private void NetReqLocalPlayer()
	{
		int peerID = RemoteSenderId;
		Player? plr = GetPlayerFromPeerID(peerID);
		if (plr != null)
		{
            RpcId(peerID, nameof(NetRecvLocalPlayer), PlayerLifecycleToken(plr));
		}
		else
		{
			Root.Network.DisconnectPeer(peerID, "INTERNAL BUG: Player not found on server, please rejoin", NetworkService.DisconnectionCodeEnum.PlayerNotFound);
		}
	}

	[NetRpc(AuthorityMode.Server, CallLocal = false, TransferMode = TransferMode.Reliable)]
	private void NetRecvLocalPlayer(string plrName)
	{
        LocalPlayer = ResolvePlayerLifecycleToken(plrName)!;
		if (LocalPlayer == null)
		{
			Root.Network.DisconnectSelf("INTERNAL BUG: Player not found, please rejoin", NetworkService.DisconnectionCodeEnum.PlayerNotFound);
			return;
		}
		LocalPlayer.OnNetReady();
		Root.Network.OnLocalPlayerReady();
	}

	internal void AdminKick(string username)
	{
		if (GetPlayer(username) is Player plr)
		{
			plr.AdminKick();
		}
	}
}
