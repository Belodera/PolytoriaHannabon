// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using MemoryPack;
using Polytoria.Attributes;
using Polytoria.Networking;
using Polytoria.Scripting;
using Polytoria.Utils;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Stat : Instance
{
	private string _displayName = "";
	private bool _visible = true;

	internal Dictionary<Player, object?> PlayerToStat = [];
	public PTSignal<Player, object?> PlayerStatChanged = new();

	private readonly Dictionary<int, double> _pendingDoubles = [];
	private readonly Dictionary<int, string> _pendingStrings = [];
	private Players? _playersOwner;
	private PTSignalConnection _playerAddedConnection;
	private PTSignalConnection _playerRemovedConnection;
	private long _playersBindingGeneration;
	private bool _retiring;

	[Editable, ScriptProperty, DefaultValue("")]
	public string DisplayName
	{
		get => _displayName;
		set
		{
			_displayName = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(true)]
	public bool Visible
	{
		get => _visible;
		set
		{
			if (_visible == value)
			{
				return;
			}

			_visible = value;
			OnPropertyChanged();
		}
	}

	[ScriptMethod]
	public string GetDisplayName()
	{
		return _displayName == string.Empty ? Name : _displayName;
	}

	public override void Ready()
	{
		if (_retiring) return;
		if (!ReferenceEquals(_playersOwner, Root.Players))
		{
			ReleasePlayerSignals();
			if (_retiring) return;
			// Disconnect publishes Unsubscribed; a reentrant Ready may already
			// have installed the next owner while the old tokens were released.
			if (_playersOwner == null) BindPlayerSignals(Root.Players);
		}
		if (_retiring) return;
		if (!Root.Network.IsServer)
			RpcId(1, nameof(NetReqPlayerStats));

		base.Ready();
	}

	private void BindPlayerSignals(Players owner)
	{
		_playersOwner = owner;
		long generation = ++_playersBindingGeneration;
		try
		{
			var removed = owner.PlayerRemoved.Connect(new PTCallback(args => OnPlayerRemoved((Player)args[0]!)));
			if (generation != _playersBindingGeneration || _retiring)
			{
				removed.Disconnect();
				return;
			}
			_playerRemovedConnection = removed;
			var added = owner.PlayerAdded.Connect(new PTCallback(args => OnPlayerAdded((Player)args[0]!)));
			if (generation != _playersBindingGeneration || _retiring) added.Disconnect();
			else _playerAddedConnection = added;
		}
		catch
		{
			if (generation == _playersBindingGeneration) ReleasePlayerSignals();
			throw;
		}
	}

	private void ReleasePlayerSignals()
	{
		_playersOwner = null;
		_playersBindingGeneration++;
		var removed = _playerRemovedConnection;
		var added = _playerAddedConnection;
		_playerRemovedConnection = default;
		_playerAddedConnection = default;
		try { removed.Disconnect(); }
		finally { added.Disconnect(); }
	}

	public override void PreDelete()
	{
		if (_retiring) return;
		_retiring = true;
		try { ReleasePlayerSignals(); }
		finally { base.PreDelete(); }
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetReqPlayerStats()
	{
		int peerID = RemoteSenderId;
		if (!Root.Network.TryConsumePlayerStatsRequest(peerID)) return;
		List<PlayerStatData> data = [];
		foreach (var (player, obj) in PlayerToStat)
		{
			PlayerStatData s = new() { UserID = player.UserID };
			if (obj is double d)
			{
				s.NumberValue = d;
			}
			else if (obj is string str)
			{
				s.StringValue = str;
			}
			data.Add(s);
		}
		byte[] raw = SerializeUtils.Serialize<PlayerStatData[]>([.. data]);
		RpcId(peerID, nameof(NetRecvPlayerStats), raw);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvPlayerStats(byte[] raw)
	{
		var stats = SerializeUtils.Deserialize<PlayerStatData[]>(raw) ?? [];
		foreach (var stat in stats)
		{
			Player? plr = Root.Players.GetPlayerByID(stat.UserID);
			if (plr != null)
			{
				if (stat.StringValue != null)
					InternalSet(plr, stat.StringValue);
				else if (stat.NumberValue != null)
					InternalSet(plr, stat.NumberValue.Value);
			}
			else
			{
				if (stat.StringValue != null)
					_pendingStrings[stat.UserID] = stat.StringValue;
				else if (stat.NumberValue != null)
					_pendingDoubles[stat.UserID] = stat.NumberValue.Value;
			}
		}
	}

	private void OnPlayerAdded(Player plr)
	{
		if (_pendingDoubles.TryGetValue(plr.UserID, out double dval))
		{
			InternalSet(plr, dval);
			_pendingDoubles.Remove(plr.UserID);
		}
		if (_pendingStrings.TryGetValue(plr.UserID, out string? sval))
		{
			InternalSet(plr, sval);
			_pendingStrings.Remove(plr.UserID);
		}
	}

	private void OnPlayerRemoved(Player plr)
	{
		PlayerToStat.Remove(plr);
		_pendingDoubles.Remove(plr.UserID);
		_pendingStrings.Remove(plr.UserID);
	}

	[ScriptMethod]
	public void Set(Player player, double val)
	{
		InternalSet(player, val);
		if (HasAuthority)
			Rpc(nameof(NetSetDouble), player.UserID, val);
	}

	[ScriptMethod]
	public void Set(Player player, string val)
	{
		InternalSet(player, val);
		if (HasAuthority)
			Rpc(nameof(NetSetString), player.UserID, val);
	}

	internal void InternalSet(Player player, double val)
	{
		PlayerToStat[player] = val;
		PlayerStatChanged?.Invoke(player, val);
		player.StatChanged.Invoke(this, val);
	}

	internal void InternalSet(Player player, string val)
	{
		PlayerToStat[player] = val;
		PlayerStatChanged?.Invoke(player, val);
		player.StatChanged.Invoke(this, val);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetSetDouble(int playerID, double val)
	{
		Player? plr = Root.Players.GetPlayerByID(playerID);
		if (plr != null)
			InternalSet(plr, val);
		else
			_pendingDoubles[playerID] = val;
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetSetString(int playerID, string val)
	{
		Player? plr = Root.Players.GetPlayerByID(playerID);
		if (plr != null)
			InternalSet(plr, val);
		else
			_pendingStrings[playerID] = val;
	}

	[ScriptMethod]
	public object? Get(Player player)
	{
		if (PlayerToStat.TryGetValue(player, out var val))
		{
			return val;
		}
		return null;
	}

	[ScriptMethod]
	public double GetTotalForTeam(Team team)
	{
		double total = 0;
		var plrs = team.GetPlayers();

		foreach (var plr in plrs)
		{
			var val = Get(plr);
			if (val is double d)
			{
				total += d;
			}
		}

		return total;
	}

	[ScriptMethod]
	public string GetDisplayValue(Player plr)
	{
		object? val = Get(plr);
		string displayTxt = "0";

		if (val != null)
		{
			if (val is double d)
			{
				displayTxt = d.ToKMB();
			}
			else
			{
				displayTxt = val.ToString() ?? "N/A";
			}
		}

		return displayTxt;
	}

	[MemoryPackable]
	public partial struct PlayerStatData
	{
		public int UserID;
		public string? StringValue;
		public double? NumberValue;
	}
}
