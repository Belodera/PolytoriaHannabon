// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Datamodel.Data;
using Polytoria.Datamodel.Services;
using Polytoria.Networking;
using Polytoria.Scripting;
using System;

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class NetworkEvent : Instance
{
	// Match the declared DefaultValue and Roblox RemoteEvent's reliable delivery.
	// A property attribute does not initialize this backing field for New/Clone.
	private bool _reliable = true;

	/// <summary>
	/// Fires when the server receives a message from the client.
	/// </summary>
	[ScriptProperty] public PTSignal<Player, NetMessage> InvokedServer { get; private set; } = new();
	/// <summary>
	/// Fires when the client receives a message from the server.
	/// </summary>
	[ScriptProperty] public PTSignal<NetMessage> InvokedClient { get; private set; } = new();
	[ScriptLegacyProperty("OnServerEvent")] public PTSignal RobloxOnServerEvent { get; private set; } = new();
	[ScriptLegacyProperty("OnClientEvent")] public PTSignal RobloxOnClientEvent { get; private set; } = new();

	/// <summary>
	/// Fires when the client receives a message from the server.
	/// </summary>
	[ScriptLegacyProperty("InvokedClient")] public PTSignal LegacyInvokedClient { get; private set; } = new();

	/// <summary>
	/// Determine whether this network event should send messages reliably. It's recommended to enable this option when sending a large number of messages.
	/// </summary>
	[Editable, ScriptProperty, DefaultValue(true)]
	public bool Reliable
	{
		get => _reliable;
		set
		{
			_reliable = value;
			OnPropertyChanged();
		}
	}

	/// <summary>
	/// Sends a network event to the server from the client.
	/// </summary>
	/// <param name="msg"></param>
	[ScriptMethod]
	public void InvokeServer(NetMessage? msg = null, object? _ = null)
	{
		if (Root.Network.IsServer) throw new System.InvalidOperationException("InvokeServer can only be called from client");
		msg ??= new();

		if (Reliable)
		{
			RpcId(1, nameof(NetServerRecvMsg), msg.Serialize());
		}
		else
		{
			RpcId(1, nameof(NetServerRecvMsgUnreliable), msg.Serialize());
		}
	}

	/// <summary>
	/// Sends a network event to a specific player from the server
	/// </summary>
	/// <param name="msg">message</param>
	/// <param name="player">player</param>
	/// <exception cref="System.InvalidOperationException"></exception>
	[ScriptMethod]
	public void InvokeClient(NetMessage? msg = null, Player? player = null)
	{
		if (!Root.Network.IsServer) throw new System.InvalidOperationException("InvokeClient can only be called from server");
		ArgumentNullException.ThrowIfNull(player);
		if (IsDeleted || !Root.Network.IsCurrentPlayerSession(player)) return;
		msg ??= new();

		if (Reliable)
		{
			RpcId(player.PeerID, nameof(NetClientRecvMsg), msg.Serialize());
		}
		else
		{
			RpcId(player.PeerID, nameof(NetClientRecvMsgUnreliable), msg.Serialize());
		}
	}

	/// <summary>
	/// Sends a network event to all players from the server.
	/// </summary>
	/// <param name="msg">NetMessage to send</param>
	/// <exception cref="System.InvalidOperationException"></exception>
	[ScriptMethod]
	public void InvokeClients(NetMessage? msg = null)
	{
		if (!Root.Network.IsServer) throw new System.InvalidOperationException("InvokeClients can only be called from server");
		msg ??= new();

		if (Reliable)
		{
			Rpc(nameof(NetClientRecvMsg), msg.Serialize());
		}
		else
		{
			Rpc(nameof(NetClientRecvMsgUnreliable), msg.Serialize());
		}
	}

	[ScriptLegacyMethod("FireServer")]
	public void RobloxFireServer(params object?[] args) => InvokeServer(RobloxRemoteArgumentCodec.Pack(args));

	[ScriptLegacyMethod("FireClient")]
	public void RobloxFireClient(Player player, params object?[] args)
	{
		if (Root.Network.IsHannabonBrowserPeer(player.PeerID))
			Root.Network.SendHannabonBrowserRemoteEvent(player, this, args);
		else
			InvokeClient(RobloxRemoteArgumentCodec.Pack(args), player);
	}

	[ScriptLegacyMethod("FireAllClients")]
	public void RobloxFireAllClients(params object?[] args)
	{
		foreach (Player player in Root.Players.GetPlayers()) RobloxFireClient(player, args);
	}

	internal void DispatchHannabonBrowserServerEvent(Player player, object?[] args)
	{
		if (IsDeleted || player == null || player.IsDeleted || !Root.Network.IsCurrentPlayerSession(player)) return;
		NetMessage message = RobloxRemoteArgumentCodec.Pack(args);
		InvokedServer.Invoke(player, message);
		if (IsDeleted || player.IsDeleted || !Root.Network.IsCurrentPlayerSession(player)) return;
		RobloxOnServerEvent.InvokeDirect([player, .. args]);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetClientRecvMsg(byte[] rawdata)
	{
		RecvMsg(rawdata, RemoteSenderId);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.UnreliableOrdered)]
	private void NetClientRecvMsgUnreliable(byte[] rawdata)
	{
		RecvMsg(rawdata, RemoteSenderId);
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetServerRecvMsg(byte[] rawdata)
	{
		RecvMsg(rawdata, RemoteSenderId);
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.UnreliableOrdered)]
	private void NetServerRecvMsgUnreliable(byte[] rawdata)
	{
		RecvMsg(rawdata, RemoteSenderId);
	}

	private async void RecvMsg(byte[] rawdata, int sentBy)
	{
		NetworkService? network = null;
		bool admitted = false;
		long senderGeneration = 0;
		try
		{
			World world = Root;
			network = world.Network;
			bool isServer = network.IsServer;
			Player? sender = isServer ? world.Players.GetPlayerFromPeerID(sentBy) : null;
			if (isServer && sender == null) return;
			senderGeneration = isServer ? network.GetPeerConnectionGeneration(sentBy) : 0;
			if (isServer && !network.TryBeginNetworkEventReceive(sentBy, senderGeneration, rawdata.Length, out bool startDisconnect))
			{
				if (startDisconnect)
					network.DisconnectPeer(sentBy, "Network event receive limit exceeded.", NetworkService.DisconnectionCodeEnum.NetInstanceFailure);
				return;
			}
			admitted = isServer;

			NetMessage msg = await NetMessage.Deserialize(rawdata, world);
			if (IsDeleted || world.IsDeleted || network.IsDeleted || network.IsShuttingDown
				|| !ReferenceEquals(Root, world) || !ReferenceEquals(world.Network, network)) return;

			if (isServer)
			{
				if (sender == null || sender.IsDeleted
					|| !ReferenceEquals(world.Players.GetPlayerFromPeerID(sentBy), sender)) return;
				InvokedServer.Invoke(sender, msg);
				// Script callbacks can synchronously delete this event or retire its
				// sender. Do not run the legacy subscribers for that stale dispatch.
				if (IsDeleted || world.IsDeleted || network.IsDeleted || network.IsShuttingDown
					|| !ReferenceEquals(Root, world) || !ReferenceEquals(world.Network, network)
					|| sender.IsDeleted || !network.IsCurrentPlayerSession(sender)) return;
				RobloxOnServerEvent.InvokeDirect([sender, .. RobloxRemoteArgumentCodec.Unpack(msg)]);
			}
			else
			{
				LegacyInvokedClient.Invoke(null, msg);
				InvokedClient.Invoke(msg);
				RobloxOnClientEvent.InvokeDirect(RobloxRemoteArgumentCodec.Unpack(msg));
			}
		}
		catch (Exception e)
		{
			GD.PushError(e);
		}
		finally
		{
			if (admitted) network?.CompleteNetworkEventReceive(sentBy, senderGeneration);
		}
	}

}
