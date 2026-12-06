// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using MemoryPack;
using Polytoria.Attributes;
using Polytoria.Client;
using Polytoria.Client.Networking;
using Polytoria.Client.WebAPI;
using Polytoria.Client.WebAPI.Interfaces;
using Polytoria.Datamodel.Data;
using Polytoria.Networking;
using Polytoria.Networking.Interfaces;
using Polytoria.Networking.RateLimiters;
using Polytoria.Networking.Synchronizers;
using Polytoria.Schemas.API;
using Polytoria.Shared;
using Polytoria.Utils;
using Polytoria.Utils.DTOs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;


namespace Polytoria.Datamodel.Services;

// Both ends construct this service and its synchronizers locally. Their
// control packets must always use the shared path, even if an ID is assigned.
[ExplorerExclude, SaveIgnore, Internal, NoSync]
public sealed partial class NetworkService : Instance
{
	private const int MaxDeferredNetworkDispatches = 4096;
	private const int MaxDeferredNetworkDispatchesPerPeer = 128;
	private int _pendingDeferredNetworkDispatches;
	private readonly object _deferredDispatchGate = new();
	private readonly Dictionary<(int PeerID, long Generation), int> _deferredDispatchesByPeer = [];
	private readonly HashSet<(int PeerID, long Generation)> _deferredDispatchDisconnects = [];
	private readonly object _disconnectWaitGate = new();
	private readonly HashSet<(int PeerID, long Generation)> _disconnectWaits = [];
	private const int PingIntervalMs = 250; // Ping interval
	private const int AuthWaitTimeoutSec = 15; // Time wait before user disconnects due to auth timeout
	private const int BrowserAdmissionCloseGraceAttempts = 8; // Two seconds let an admission-recovery socket close dispatch.
	private const int HeartbeatIntervalSec = 10; // Server heartbeat interval
	private const int HeartbeatBeforeCheckPlayers = 5; // Server wait before checking players
	private const float ConnectTimeoutSec = 90; // Timeout kick if player is not ready

	// TODO: Narrow this down
	private const int MaxBroadcastPacketPerSec = 100;

	public const string TerminationMessage = "Your Hannabon account has been terminated, please visit the website for more info.";
	public const string AuthFailureMessage = "Authentication failure, Please try again.";
	public const string IntegrityFailureMessage = "Integrity failure, please update your client.";
	public const string NetworkModeMismatchMessage = "Network mode mismatch.";
	public const string MultipleDeviceMessage = "Another device is already playing using this account, please leave the game first then try again.";
	public const string ConnectTimeoutMessage = "Connection timeout";

	private static readonly Dictionary<NetworkInstance.NetInstanceErrorEnum, string> _netInstanceErrorMessages = new()
	{
		{ NetworkInstance.NetInstanceErrorEnum.DataChannelConnectFailure, "Couldn't connect to the data channel, please try rejoining" },
		{ NetworkInstance.NetInstanceErrorEnum.InboundQueueOverflow, "Too much network data arrived before the game could process it. Please rejoin." }
	};

	private const ENetConnection.CompressionMode CompressionMode = ENetConnection.CompressionMode.Fastlz;

	public event Action? ServerStarted;
	public event Action? ClientWorldReady;
	public event Action? ClientReady;
	public event Action? ClientConnectedToServer;
	public event Action<string, DisconnectionCodeEnum>? ClientDisconnected;
	public event Action<int>? PeerPreInit;

	public NetworkTransformSync TransformSync { get; private set; } = new();
	public NetworkPropSync PropSync { get; private set; } = new();
	public NetworkReplicateSync ReplicateSync { get; private set; } = new();
	public NetworkScriptSync ScriptSync { get; private set; } = new();

	public NetworkInstance? NetInstance = null;
	public bool IsServer = false;
	public bool IsDisconnected = false;
	public bool IsShuttingDown = false;
	public bool ClientConnected = false;


	// Rate limiters
	private readonly Dictionary<int, RateLimiters> _peerRateLimiters = [];
	private readonly Dictionary<int, long> _peerConnectionGenerations = [];
	private readonly Dictionary<int, long> _peerTransportEpochs = [];
	// A peer ID can be reused before its old Player finishes disconnect cleanup.
	// Bind each Player to the authentication generation that created it.
	private readonly Dictionary<Player, long> _playerConnectionGenerations = [];
	// Keep the transport origin attached to the Player object until disconnect
	// cleanup finishes; NetworkInstance removes peer identities before its queued
	// PeerDisconnected callback runs.
	private readonly Dictionary<Player, long> _hannabonBrowserSessionEpochs = [];
	private readonly HashSet<int> _authResponsesAccepted = [];
	private readonly Dictionary<int, byte> _nativeBootstrapStage = [];
	private readonly Dictionary<int, (ulong WindowStart, int Count)> _scriptSourceRequests = [];
	private readonly HashSet<int> _serverLogRequestsByPeer = [];
	private readonly Dictionary<(int PeerID, long Generation), (ulong WindowStart, int Count, long Bytes, int InFlight, bool Disconnecting)> _networkEventIngress = [];
	private readonly object _remoteFunctionIngressGate = new();
	private readonly Dictionary<(int PeerID, long Generation), (int InFlight, bool Disconnecting)> _remoteFunctionIngress = [];
	private int _remoteFunctionIngressCount;
	private long _nextPeerConnectionGeneration;
	private readonly Lock _rateLimiterLock = new();

	private Players _players = null!;

	// List of active peer ids
	public List<int> ActivePeerIDs = [];

	public int LocalPeerID = 0;
	public bool IsReplicationDone = false;
	public bool IsPlaceReplicationDone = false;
	public bool IsTransformReplicateDone = false;
	public bool IsClientScriptReplicateDone = false;
	// Is production
	public bool IsProd = false;
	public NetworkModeEnum NetworkMode { get; set; } = NetworkModeEnum.Client;

	private ulong placeReplicationStartTime = 0;
	private readonly Dictionary<string, List<NetReplicateData>> _pendingReplications = [];
	private Godot.Timer _heartbeatTimer = null!;
	private ulong _heartbeatCount = 0;
	public ClientEntry Entry = null!;

	/// <summary>
	/// Integrity check layer for this network
	/// </summary>
	internal static IIntegrityCheck? IntegrityCheckLayer { get; set; }

	public void Attach(World game)
	{
		game.Network = this;
		Root = game;
		TransformSync.Name = "TransformSync";
		PropSync.Name = "PropSync";
		ReplicateSync.Name = "ReplicateSync";
		ScriptSync.Name = "ScriptSync";

		TransformSync.NetworkParent = this;
		PropSync.NetworkParent = this;
		ReplicateSync.NetworkParent = this;
		ScriptSync.NetworkParent = this;

		TransformSync.NetService = this;
		PropSync.NetService = this;
		ReplicateSync.NetService = this;
		ScriptSync.NetService = this;

		TransformSync.Root = game;
		PropSync.Root = game;
		ReplicateSync.Root = game;
		ScriptSync.Root = game;

		Globals.BeforeQuit += BeforeQuitHandler;
	}

	public override void PreDelete()
	{
		foreach (int peer in _nativeTerrainPeers.Keys.ToArray()) ForgetNativeTerrainPeer(peer);
		_waterWakeChunks.Clear();
		_pendingNativeTerrain.Clear();
		_nativeRequestedAreas.Clear();
		SetProcess(false);
		_pendingTerrainCopies.Clear();_terrainRegionBlocks.Clear();
		IsShuttingDown = true;
        foreach (int peer in _browserAdmissionCatchups.Keys.ToArray())
            CancelHannabonBrowserAdmissionCatchup(peer);
		foreach (var transaction in _streamTransactions.Values)
		{
			transaction.WindowCatchup?.Dispose();
			transaction.LogicalCatchupPackets?.Dispose();
			transaction.NextLogicalCatchupPacket = null;
			transaction.LogicalCatchupIds = null;
		}
		foreach (int peer in _streamRequestsByPeer.Keys.ToArray())
			CancelStreamingRequests(peer);
		CancelAllHannabonBrowserClientInvocations("Network service was deleted during InvokeClient.");
		foreach (int peerID in _hannabonBrowserDeferredRemotes.Keys.ToArray())
			ClearHannabonBrowserDeferredRemotePackets(peerID);
		_hannabonBrowserDeferredRemotes.Clear();
		_hannabonBrowserDeferredRemoteBytesByPeer.Clear();
		_hannabonBrowserDeferredRemoteCount = 0;
		_hannabonBrowserDeferredRemoteBytes = 0;
		Globals.BeforeQuit -= BeforeQuitHandler;

		if (NetInstance != null)
		{
			NetInstance.PeerConnectedWithEpoch -= OnPeerConnected;
			NetInstance.PeerDisconnectedWithEpoch -= OnPeerDisconnected;
			NetInstance.ClientConnected -= ConnectedToServer;
			NetInstance.ClientError -= ConnectionFailed;
			NetInstance.ClientDisconnected -= ServerDisconnected;
			NetInstance.MessageReceivedWithContext -= OnMessageRecv;
			NetInstance.Shutdown();
			NetInstance = null;
		}

		if (_heartbeatTimer != null && GodotObject.IsInstanceValid(_heartbeatTimer))
		{
			_heartbeatTimer.Timeout -= ServerSendHeartbeat;
			_heartbeatTimer.Stop();
			_heartbeatTimer.QueueFree();
		}

		if (_players != null)
		{
			_players.PlayerAdded.Disconnect(OnPlayerAdded);
			_players.PlayerRemoved.Disconnect(OnPlayerRemoved);
		}

		ActivePeerIDs.Clear();
		_peerConnectionGenerations.Clear();
		_peerTransportEpochs.Clear();
		_playerConnectionGenerations.Clear();
		_hannabonBrowserSessionEpochs.Clear();
		_pendingReplications.Clear();
		lock (_rateLimiterLock)
		{
			_peerRateLimiters.Clear();
		}

		// Null all events
		ServerStarted = null;
		ClientWorldReady = null;
		ClientReady = null;
		ClientConnectedToServer = null;
		ClientDisconnected = null;
		PeerPreInit = null;

		Root.Network = null!;

		base.PreDelete();
	}

	private void BeforeQuitHandler()
	{
		if (ClientConnected)
		{
			DisconnectSelf();
		}
	}

	private void InitNodes()
	{
		_players = Root.FindChild<Players>("Players")!;
	}

	private void SetupNetwork()
	{
		Root.ListenToNetworkService();
	}

	private void SetupPeer()
	{
		NetInstance?.MessageReceivedWithContext += OnMessageRecv;
	}

	private static void ValidateAuthority(RpcDispatchEntry entry, NetworkedObject netObj, int originFromPeer, TransferMode tfm, InternalNetMsg.InternalNetMsgPayload netMsg)
	{
		// Check if packet flag matches
		if (entry.TransferMode == TransferMode.Reliable && tfm != TransferMode.Reliable) throw new NetworkException($"Flag mismatch (expected {entry.TransferMode} but got {tfm}) ({entry.Name})");

		if (entry.AuthorMode == AuthorityMode.Server)
		{
			// Check if is server
			if (originFromPeer != 1) throw new NetworkException($"Invalid authority, author mode is Server but is from peer {originFromPeer} ({entry.Name})");
		}
		else if (entry.AuthorMode == AuthorityMode.Authority)
		{
			// Check if is authority
			if (originFromPeer != 1 && originFromPeer != netObj.NetworkAuthority) throw new NetworkException($"Invalid authority, author is {netObj.NetworkAuthority} but is from peer {originFromPeer} ({entry.Name})");
		}
		else if (entry.AuthorMode == AuthorityMode.Any)
		{
			// Check if is authority
			if (originFromPeer != 1 && netMsg.BroadcastAll && entry.AllowToServerOnly) throw new NetworkException($"Broadcast to server only rule violation, from peer {originFromPeer} ({entry.Name})");
		}
	}

	private void OnMessageRecv(int fromPeer, byte[] data, TransferMode tfm, NetworkMessageContext context)
	{
		if (NetInstance == null) return;
		if (IsServer && !NetInstance.IsCurrentMessageConnection(fromPeer, context)) return;
		// Dispatch by the immutable packet role, never by a peer-ID lookup that
		// can change concurrently during disconnect/reconnect. Browser JSON must
		// never fall through to the native MemoryPack decoder after retirement.
		if (TryHandleHannabonBrowserMessage(fromPeer, data, context.IsBrowserRuntime, IsServer ? context.ReceivedAtMsec : null, IsServer ? context.ReceivedAtStopwatchTicks : null)) return;
		// Before MemoryPack materializes InternalNetMsgPayload.ByteArrays, keep
		// unauthenticated native RPCs below the largest supported auth envelope.
		// Large authenticated replication packets remain governed by their own
		// sync-specific admission and transport limits.
		if (IsServer && fromPeer > 1 && !IsAuthenticatedPeer(fromPeer)
			&& !CanAcceptUnauthenticatedNativePacket(data.Length))
		{
			DisconnectPeer(fromPeer, "Unauthenticated native packet exceeds its size limit.", DisconnectionCodeEnum.AuthFailure);
			return;
		}
		try
		{
			InternalNetMsg.InternalNetMsgPayload netMsg = SerializeUtils.Deserialize<InternalNetMsg.InternalNetMsgPayload>(data)
				?? throw new NetworkException("Message is invalid");
			if (TraceNativeInstanceStream && netMsg.TargetMethod == NetworkReplicateSync.NativeInstanceDeltaWireId)
				PT.Print($"Native Instance packet: target={netMsg.Target}, bytes={data.Length}, native={NativeInstanceStreamingClient}, ready={IsPlaceReplicationDone}");

			NetworkedObject? netObj = null;
			if (netMsg.Target.StartsWith("i:"))
			{
				string networkId = netMsg.Target[2..];
				netObj = Root.GetNetObjectFromID(networkId);
				if (netObj==null && NativeInstanceStreamingClient && IsPlaceReplicationDone) return;
				if (netObj == null || !netObj.IsPropReady)
				{
					DispatchWhenReady(fromPeer, netMsg, tfm, networkId);
					return;
				}
			}
			else
			{
				netObj = Root.GetNetObj(netMsg.Target);
			}

			if (netObj == null) return;
			DispatchMessage(fromPeer, netMsg, tfm, netObj);
		}
		catch (Exception ex)
		{
			if (OS.IsDebugBuild())
			{
				PT.PrintErr("Invalid Packet: ", ex);
			}
		}
	}

	private const int MaxUnauthenticatedNativePacketBytes = 2 * 1024 * 1024;
	internal static bool CanAcceptUnauthenticatedNativePacket(int byteCount) =>
		byteCount >= 0 && byteCount <= MaxUnauthenticatedNativePacketBytes;

	private async void DispatchWhenReady(int fromPeer, InternalNetMsg.InternalNetMsgPayload netMsg, TransferMode tfm, string networkId)
	{
		World world = Root;
		long peerGeneration = IsServer && fromPeer > 1 ? _peerConnectionGenerations.GetValueOrDefault(fromPeer) : 0;
		if (IsServer && fromPeer > 1 && (peerGeneration <= 0 || !IsAuthenticatedPeer(fromPeer)))
		{
			DisconnectPeer(fromPeer, "Unauthenticated network call.", DisconnectionCodeEnum.AuthFailure);
			return;
		}
		if (!TryReserveDeferredDispatch(fromPeer, peerGeneration, out bool startDisconnect))
		{
			if (startDisconnect && IsServer && fromPeer > 1)
				DisconnectPeer(fromPeer, "Too many network calls are waiting for replicated objects.", DisconnectionCodeEnum.NetInstanceFailure);
			else if (startDisconnect && !IsServer)
				DisconnectSelf("Too many network calls are waiting for replicated objects.", DisconnectionCodeEnum.NetInstanceFailure);
			return;
		}

		try
		{
			NetworkedObject? netObj = await world.WaitForNetObjectAsync(networkId, timeoutMs: 10000);
			bool samePeerGeneration = !IsServer || fromPeer <= 1 || IsCurrentPeerConnection(fromPeer, peerGeneration);
			if (netObj != null && !world.IsDeleted && !IsDeleted && !IsShuttingDown
				&& ReferenceEquals(Root, world) && samePeerGeneration)
			{
				DispatchMessage(fromPeer, netMsg, tfm, netObj);
			}
		}
		catch (Exception ex)
		{
			if (OS.IsDebugBuild())
			{
				PT.PrintErr("Invalid deferred packet: ", ex, "\nOrigin stack trace: ", netMsg.StackTrace);
			}
		}
		finally
		{
			Interlocked.Decrement(ref _pendingDeferredNetworkDispatches);
			ReleaseDeferredDispatch(fromPeer, peerGeneration);
		}
	}

	private bool TryReserveDeferredDispatch(int peerID, long generation, out bool startDisconnect)
	{
		startDisconnect = false;
		if (IsServer && peerID > 1 && generation <= 0) return false;
		int globalCount = Interlocked.Increment(ref _pendingDeferredNetworkDispatches);
		lock (_deferredDispatchGate)
		{
			var key = (peerID, generation);
			int peerCount = _deferredDispatchesByPeer.GetValueOrDefault(key);
			if (globalCount > MaxDeferredNetworkDispatches || peerCount >= MaxDeferredNetworkDispatchesPerPeer)
			{
				Interlocked.Decrement(ref _pendingDeferredNetworkDispatches);
				startDisconnect = _deferredDispatchDisconnects.Add(key);
				return false;
			}
			_deferredDispatchesByPeer[key] = peerCount + 1;
			return true;
		}
	}

	private void ReleaseDeferredDispatch(int peerID, long generation)
	{
		lock (_deferredDispatchGate)
		{
			var key = (peerID, generation);
			if (!_deferredDispatchesByPeer.TryGetValue(key, out int count)) return;
			if (count <= 1) _deferredDispatchesByPeer.Remove(key);
			else _deferredDispatchesByPeer[key] = count - 1;
		}
	}

	private void ClearDeferredDispatchPeer(int peerID)
	{
		lock (_deferredDispatchGate)
		{
			foreach (var key in _deferredDispatchesByPeer.Keys.Where(key => key.PeerID == peerID).ToArray())
				_deferredDispatchesByPeer.Remove(key);
			foreach (var key in _deferredDispatchDisconnects.Where(key => key.PeerID == peerID).ToArray())
				_deferredDispatchDisconnects.Remove(key);
		}
	}

	private void DispatchMessage(int fromPeer, InternalNetMsg.InternalNetMsgPayload netMsg, TransferMode tfm, NetworkedObject netObj)
	{
		try
		{
			int originFromPeer = (fromPeer == 1 && netMsg.OriginSender != 0) ? netMsg.OriginSender : fromPeer;

			RpcDispatchEntry dispatch = RpcDispatchRegistry.GetEntry(netObj.GetType(), netMsg.TargetMethod);
			ValidateAuthority(dispatch, netObj, originFromPeer, tfm, netMsg);

			if (netMsg.BroadcastAll && IsServer)
			{
				bool canSend;

				if (originFromPeer != 1)
				{
					lock (_rateLimiterLock)
					{
						var rateLimiter = _peerRateLimiters[originFromPeer];
						if (tfm == TransferMode.Reliable)
						{
							canSend = rateLimiter.Reliable.TryAccept();
						}
						else
						{
							canSend = rateLimiter.Unreliable.TryAccept();
						}
					}
				}
				else
				{
					// Don't apply rate limit if server
					canSend = true;
				}

				netMsg.OriginSender = originFromPeer;

				if (canSend)
				{
					if (Globals.UseLogRPC) PT.Print($"Broadcast {dispatch.Name} from {originFromPeer} to all");
				if (HasNativeInstanceStreams && netMsg.Target.StartsWith("i:",StringComparison.Ordinal)
					&& netObj.IsNativeWorkspaceRpcTarget())
				{
					var payload=SerializeUtils.Serialize(netMsg);
					foreach (int peer in NetInstance!.PeerIds)
						if (peer!=originFromPeer&&peer!=LocalPeerID&&!IsHannabonBrowserPeer(peer)
							&&NativeInstanceVisible(peer,netObj.NetworkedObjectID))
							NetInstance.SendMessage(peer,payload,dispatch.TransferMode,dispatch.TransferChannel);
				}
				else NetInstance!.BroadcastMessageExcept(SerializeUtils.Serialize(netMsg), dispatch.TransferMode, dispatch.TransferChannel, originFromPeer);
				}
				else
				{
					if (Globals.UseLogRPC) PT.Print($"Blocked {dispatch.Name} from {originFromPeer}");
					return;
				}
			}

			if (originFromPeer == LocalPeerID) return;

			netObj.RemoteSenderId = originFromPeer;
			try
			{
				dispatch.InvokeWire(netObj, netMsg.ByteArrays);
			}
			catch (Exception ex)
			{
				if (OS.IsDebugBuild() || TraceNativeInstanceStream && netMsg.TargetMethod == NetworkReplicateSync.NativeInstanceDeltaWireId)
				{
					PT.PrintErr(dispatch.Name, " invoke failure: ", ex);
				}
			}
			finally
			{
				netObj.RemoteSenderId = 0;
			}
		}
		catch (Exception ex)
		{
			if (OS.IsDebugBuild() || TraceNativeInstanceStream && netMsg.TargetMethod == NetworkReplicateSync.NativeInstanceDeltaWireId)
			{
				PT.PrintErr("Invalid Packet: ", ex, "\nOrigin stack trace: ", netMsg.StackTrace);
			}
		}
	}

	public void CreateServer(int port = 24221)
	{
		SetupNetwork();
		InitNodes();
		Root.ListenToNetworkService();

		if (Globals.IsInGDEditor)
		{
			GD.PushWarning("Server");
		}

		NetInstance = new();

		NetInstance.PeerConnectedWithEpoch += OnPeerConnected;
		NetInstance.PeerDisconnectedWithEpoch += OnPeerDisconnected;

		NetInstance.CreateServer(port);

		SetupPeer();

		LocalPeerID = 1;
		ActivePeerIDs.Add(1);
		IsServer = true;

		if (Globals.IsInGDEditor)
		{
			DisplayServer.WindowSetTitle("Polytoria - Server");
		}

		if (IsProd)
		{
			_heartbeatTimer = new() { OneShot = true };
			Globals.Singleton.AddChild(_heartbeatTimer);
			_heartbeatTimer.Timeout += ServerSendHeartbeat;
			ServerSendHeartbeat();
		}
		Root.Players.PlayerAdded.Connect(OnPlayerAdded);
		Root.Players.PlayerRemoved.Connect(OnPlayerRemoved);

		OnServerStarted();
		OnSessionStarted();
	}

	public void CreateWebSocketServer(int port = 24221)
	{
		SetupNetwork();
		InitNodes();
		Root.ListenToNetworkService();
		NetInstance = new();
		NetInstance.PeerConnectedWithEpoch += OnPeerConnected;
		NetInstance.PeerDisconnectedWithEpoch += OnPeerDisconnected;
		NetInstance.CreateWebSocketServer(port);
		SetupPeer();
		LocalPeerID = 1;
		ActivePeerIDs.Add(1);
		IsServer = true;
		Root.Players.PlayerAdded.Connect(OnPlayerAdded);
		Root.Players.PlayerRemoved.Connect(OnPlayerRemoved);
		OnServerStarted();
		OnSessionStarted();
	}

	public async void CreateClient(string address, int port = 24221)
	{
		SetupNetwork();

		NetInstance = new();

		NetInstance.ClientConnected += ConnectedToServer;
		NetInstance.ClientError += ConnectionFailed;
		NetInstance.ClientDisconnected += ServerDisconnected;

		try { await NetInstance.CreateClient(address, port); }
		catch (Exception exception)
		{
			PT.PrintErr("Client connection setup failed: ", exception.Message);
			ConnectionFailed(NetworkInstance.NetInstanceErrorEnum.DataChannelConnectFailure);
			return;
		}

		SetupPeer();
		OnSessionStarted();
	}

	public async void CreateWebSocketClient(string url)
	{
		SetupNetwork();
		NetInstance = new();
		NetInstance.ClientConnected += ConnectedToServer;
		NetInstance.ClientError += ConnectionFailed;
		NetInstance.ClientDisconnected += ServerDisconnected;
		try { await NetInstance.CreateWebSocketClient(url); }
		catch (Exception exception)
		{
			PT.PrintErr("WebSocket connection setup failed: ", exception.Message);
			ConnectionFailed(NetworkInstance.NetInstanceErrorEnum.DataChannelConnectFailure);
			return;
		}
		SetupPeer();
		OnSessionStarted();
	}

	private async void ServerSendHeartbeat()
	{
		if (IsShuttingDown) return;
		_heartbeatCount++;

		try
		{
			APIHeartbeatResponse res = await PolyServerAPI.SendHeartbeat(Root.Players.GetPlayerIDArray());
			if (IsShuttingDown || IsDeleted) return;
			foreach (int r in res.Remove ?? [])
			{
				Player? player = Root.Players.GetPlayerByID(r);
				if (player != null)
				{
					DisconnectPeer(player.PeerID, TerminationMessage, DisconnectionCodeEnum.UserTerminated);
				}
			}
		}
		catch (Exception ex)
		{
			PT.PrintErr("Server heartbeat failure: ", ex);
		}
		finally
		{
			if (!IsShuttingDown && GodotObject.IsInstanceValid(_heartbeatTimer))
			{
				_heartbeatTimer.Start(HeartbeatIntervalSec);
			}
		}

		// A failed upstream heartbeat must not keep an empty native server alive.
		if (!IsShuttingDown && !IsDeleted && _heartbeatCount > HeartbeatBeforeCheckPlayers && Root.Players.AbsolutePlayersCount <= 0)
		{
			PT.Print("No players, shutting down");
			ShutdownServer();
		}
	}

	private void OnPlayerAdded(Player player)
	{
		if (IsProd)
		{
			Dictionary<string, string> data = new()
			{
				{ "userID", player.UserID.ToString() }
			};
			_ = PolyServerAPI.LogServerEvent(ServerEventType.ClientConnected, data);
		}
		OnPlayerChanged();
	}

	private void OnPlayerRemoved(Player player)
	{
		long removedGeneration = _playerConnectionGenerations.GetValueOrDefault(player);
		long currentGeneration = _peerConnectionGenerations.GetValueOrDefault(player.PeerID);
		_playerConnectionGenerations.Remove(player);
		if (currentGeneration == 0 || IsPlayerSessionGenerationCurrent(removedGeneration, currentGeneration))
            ReleaseHannabonDragDetectorPeer(player.PeerID);
		if (IsProd)
		{
			Dictionary<string, string> data = new()
			{
				{ "userID", player.UserID.ToString() }
			};
			_ = PolyServerAPI.LogServerEvent(ServerEventType.ClientDisconnected, data);
		}
		OnPlayerChanged();
	}

	private void OnPlayerChanged()
	{
		NetInstance?.AdaptBandwidth(_players.PlayersCount);
	}

	private async void OnPeerConnected(int peerID, long transportEpoch)
	{
		if (NetInstance == null || !NetworkInstance.IsConnectionEpochCurrent(transportEpoch, NetInstance.GetConnectionEpoch(peerID))) return;
		long priorGeneration = _peerConnectionGenerations.GetValueOrDefault(peerID);
		long priorTransportEpoch = _peerTransportEpochs.GetValueOrDefault(peerID);
		if (priorGeneration > 0 && priorTransportEpoch == transportEpoch) return;
		ClearPeerConnectionState(peerID, priorGeneration, priorTransportEpoch,
			retirePlayer: priorGeneration > 0 || priorTransportEpoch > 0);
		_peerConnectionGenerations[peerID] = ++_nextPeerConnectionGeneration;
		_peerTransportEpochs[peerID] = transportEpoch;
		_authResponsesAccepted.Remove(peerID);
		_nativeBootstrapStage.Remove(peerID);
		_hannabonBrowserLastInvokeRequestID.Remove(peerID);
		_scriptSourceRequests.Remove(peerID);
		lock (_rateLimiterLock)
		{
			_serverLogRequestsByPeer.Remove(peerID);
		}
		long peerGeneration = _peerConnectionGenerations[peerID];
		lock (_rateLimiterLock)
		{
			_peerRateLimiters[peerID] = new();
		}

		if (IsHannabonBrowserPeer(peerID))
		{
			await AuthenticateTrustedBrowserPeer(peerID);
			return;
		}

		RpcId(peerID, nameof(NetRequestAuth), peerID);

		await Globals.Singleton.WaitAsync(AuthWaitTimeoutSec);
		if (IsShuttingDown || IsDeleted || !IsCurrentPeerConnection(peerID, peerGeneration)) return;
		Player? plr = _players.GetPlayerFromPeerID(peerID);
		if (plr == null)
		{
			DisconnectPeer(peerID, "Authentication Timeout", DisconnectionCodeEnum.AuthTimeout);
		}
	}

	private void OnPeerDisconnected(int peerID, long transportEpoch)
	{
		if (!_peerTransportEpochs.TryGetValue(peerID, out long registeredEpoch)
			|| !NetworkInstance.IsConnectionEpochCurrent(transportEpoch, registeredEpoch)) return;
		ClearPeerConnectionState(peerID, _peerConnectionGenerations.GetValueOrDefault(peerID), registeredEpoch, retirePlayer: true);
	}

	private void ClearPeerConnectionState(int peerID, long expectedGeneration, long expectedTransportEpoch, bool retirePlayer)
	{
		// Call only after the current or retiring transport epoch has been
		// validated. This reset is synchronous and always runs before a replacement
		// generation is installed, so peer-ID keyed maps cannot erase new state.
		if (expectedGeneration > 0 && _peerConnectionGenerations.GetValueOrDefault(peerID) != expectedGeneration) return;
		if (expectedTransportEpoch > 0 && _peerTransportEpochs.GetValueOrDefault(peerID) != expectedTransportEpoch) return;
		ClearHannabonBrowserDeferredRemotePackets(peerID);
		CancelHannabonBrowserClientInvocations(peerID);
		ClearDeferredDispatchPeer(peerID);
		ClearRemoteFunctionIngressPeer(peerID);
		ClearPeerStreamingSessionState(peerID);
		ActivePeerIDs.Remove(peerID);
		_authResponsesAccepted.Remove(peerID);
		_nativeBootstrapStage.Remove(peerID);
		_scriptSourceRequests.Remove(peerID);
		_hannabonBrowserLastSequence.Remove(peerID);
		_hannabonBrowserBinaryPeers.Remove(peerID);
		_hannabonBrowserStreamingTransactionPeers.Remove(peerID);
		_hannabonBrowserPropertySetPeers.Remove(peerID);
        _hannabonBrowserBaselineMaskChunkPeers.Remove(peerID);
		_hannabonBrowserSourcePropertySetPeers.Remove(peerID);
		_hannabonBrowserCombinedInputAckPeers.Remove(peerID);
		_hannabonBrowserAnimationTrackPeers.Remove(peerID);
		_hannabonBrowserOutboundSequence.Remove(peerID);
		_hannabonBrowserLastInvokeRequestID.Remove(peerID);
		_hannabonBrowserSendWindows.Remove(peerID);
		_hannabonBrowserClosingPeers.Remove(peerID);
		_hannabonBrowserProtocolStrikes.Remove(peerID);
		_hannabonBrowserInputs.Remove(peerID);
		ClearHannabonOwnedPhysicsPeer(peerID);
		ClearHannabonBrowserOwnerPoseTrace(peerID);
		_hannabonBrowserAwaitingPresentation.Remove(peerID);
		_hannabonBrowserAdmissionSnapshots.Remove(peerID);
		_hannabonBrowserPendingBaselines.Remove(peerID);
		_hannabonBrowserCatchupFences.Remove(peerID);
		DiscardHannabonBrowserDeferredState(peerID);
		_hannabonBrowserPendingBubblesByPeer.Remove(peerID);
		_hannabonBrowserSnapshots.Remove(peerID);
		_hannabonBrowserBaselineAdmissions.Remove(peerID);
		lock (_rateLimiterLock)
		{
			_serverLogRequestsByPeer.Remove(peerID);
			ClearNetworkEventIngressPeerLocked(peerID, expectedGeneration);
			_peerRateLimiters.Remove(peerID);
		}
		if (_peerConnectionGenerations.GetValueOrDefault(peerID) == expectedGeneration)
			_peerConnectionGenerations.Remove(peerID);
		if (_peerTransportEpochs.GetValueOrDefault(peerID) == expectedTransportEpoch)
			_peerTransportEpochs.Remove(peerID);

		if (!retirePlayer || _players.GetPlayerFromPeerID(peerID) is not Player player) return;
		if (expectedGeneration > 0 && _playerConnectionGenerations.GetValueOrDefault(player) != expectedGeneration) return;
		player.ClearRemoteTouchContacts();
		if (_players.PeerIDToPlayer.TryGetValue(peerID, out Player? mappedPlayer) && ReferenceEquals(mappedPlayer, player))
			_players.PeerIDToPlayer.Remove(peerID);
		_players.InvokePlayerRemoved(player);
		if (IsServer)
		{
			player.NetworkParent = Root.TemporaryContainer;
			// Retire authority before a replacement peer can authenticate or send.
			foreach (NetworkedObject item in Root.GetNetworkDescendants())
				if (item is Dynamic dynamic && !dynamic.IsDeleted && dynamic.NetTransformAuthority == peerID)
					dynamic.NetTransformAuthority = LocalPeerID;
		}
		_ = FlushAndDeleteRetiredPlayerAsync(player);
	}

	private async Task FlushAndDeleteRetiredPlayerAsync(Player player)
	{
		if (IsServer)
		{
			try { await Polytoria.Scripting.Luau.LuauProvider.DrainCallbacks(); await player.FlushLegacyDataAsync(); }
			catch (Exception error) { PT.PrintErr("Player persistence departure flush failed: ", error.Message); }
		}
		try { if (!player.IsDeleted) player.ForceDelete(); }
		finally { _hannabonBrowserSessionEpochs.Remove(player); }
	}

	internal async void DisconnectPeer(int peerID, string reason = "", DisconnectionCodeEnum code = DisconnectionCodeEnum.Kicked)
	{
		long peerGeneration = _peerConnectionGenerations.GetValueOrDefault(peerID);
		if (!IsCurrentPeerConnection(peerID, peerGeneration)) return;
		var key = (peerID, peerGeneration);
		lock (_disconnectWaitGate)
			if (!_disconnectWaits.Add(key)) return;
		try
		{
			if (!IsCurrentPeerConnection(peerID, peerGeneration)) return;
			if (IsHannabonBrowserPeer(peerID))
				SendHannabonBrowserDisconnect(peerID, reason, code);
			else
				RpcId(peerID, nameof(NetRecvDisconnect), reason, (int)code);
			await Globals.Singleton.WaitAsync(3);
			if (IsShuttingDown || IsDeleted || !IsCurrentPeerConnection(peerID, peerGeneration)) return;
			NetInstance?.DisconnectPeer(peerID, true);
		}
		finally
		{
			lock (_disconnectWaitGate) _disconnectWaits.Remove(key);
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRecvDisconnect(string reason, int code)
	{
		if (code == (int)DisconnectionCodeEnum.NetInstanceFailure)
			PT.PrintWarn("Server ended network replication: ", reason);
		DisconnectSelf(reason, (DisconnectionCodeEnum)code);
	}

	internal void DisconnectSelf(string reason = "", DisconnectionCodeEnum code = DisconnectionCodeEnum.Unknown)
	{
		if (IsDisconnected) return;
		PT.Print("Shutting down network instance.");
		IsDisconnected = true;
		IsShuttingDown = true;
		NetInstance?.Shutdown();
		Callable.From(() =>
		{
			ClientDisconnected?.Invoke(reason, code);
		}).CallDeferred();
	}

	private void OnTimeoutTimer()
	{
		if (!IsPlaceReplicationDone)
		{
			DisconnectSelf("Connection Timeout", DisconnectionCodeEnum.ConnectionTimeout);
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRequestAuth(int peerID)
	{
		LocalPeerID = peerID;

		if (Globals.IsInGDEditor)
		{
			GD.PushWarning($"Client ({peerID})");
		}

		ClientPlatformEnum platform = ClientPlatformEnum.Desktop;

		if (Globals.IsMobileBuild)
		{
			platform = ClientPlatformEnum.Mobile;
		}

		string platformName = Globals.ResolveCurrentPlatform();

		byte[] pk = [];

		if (IntegrityCheckLayer != null)
		{
			pk = IntegrityCheckLayer.Generate(platformName);
		}

		RpcId(1, nameof(NetAdvertiseNativeTerrain));
		RpcId(1, nameof(NetAdvertiseNativeTerrainMovementFence));
		RpcId(1, nameof(NetAdvertiseNativeInstances));
		RpcId(1, nameof(NetAuthResponse), Entry.TestUserID, PolyAuthAPI.Token, (int)NetworkMode, (int)platform, platformName, pk);
	}


	private const int MaxNativeAuthTokenChars = 64 * 1024;
	private const int MaxNativeAuthPlatformChars = 256;
	private const int MaxNativeIntegrityPayloadBytes = 1024 * 1024;

	internal static bool CanAcceptNativeAuthPayload(int tokenChars, int platformChars, int integrityPayloadBytes) =>
		tokenChars is >= 0 and <= MaxNativeAuthTokenChars
		&& platformChars is >= 0 and <= MaxNativeAuthPlatformChars
		&& integrityPayloadBytes is >= 0 and <= MaxNativeIntegrityPayloadBytes;

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private async void NetAuthResponse(int testUserID, string userToken, int networkMode, int platform, string platformStr, byte[] pk)
	{
		if (NetInstance == null) return;
		int peerID = RemoteSenderId;
		long peerGeneration = _peerConnectionGenerations.GetValueOrDefault(peerID);
		if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;
		// Authentication performs external lookups and awaits. Accept one response
		// per connection so a pre-auth peer cannot multiply that work concurrently.
		if (!_authResponsesAccepted.Add(peerID)) return;
		// The transport mailbox permits a large single packet. Bound its auth
		// fields before integrity verification or forwarding attacker input to
		// the account API; these caps leave ample room for native tokens/signatures.
		if (userToken == null || platformStr == null || pk == null
			|| !CanAcceptNativeAuthPayload(userToken.Length, platformStr.Length, pk.Length))
		{
			DisconnectPeer(peerID, AuthFailureMessage, DisconnectionCodeEnum.AuthFailure);
			return;
		}

		if (IntegrityCheckLayer != null)
		{
			try
			{
				if (!IntegrityCheckLayer.Validate(pk, platformStr))
				{
					throw new Exception();
				}
			}
			catch
			{
				DisconnectPeer(peerID, IntegrityFailureMessage, DisconnectionCodeEnum.IntegrityFail);
				return;
			}
		}

		if (networkMode != (int)NetworkMode)
		{
			// Network type mismatch, kick
			DisconnectPeer(peerID, NetworkModeMismatchMessage, DisconnectionCodeEnum.NetworkModeMismatch);
			return;
		}

		APIValidateResponse validateRes;
		APIUserInfo userData;
		try
		{
			if (NetInstance.TryGetPeerIdentity(peerID, out NetworkPeerIdentity trustedIdentity))
			{
				validateRes = new()
				{
					CanChat = trustedIdentity.CanChat,
					UserID = trustedIdentity.PlayerID,
					IsCreator = false,
					IsAgeRestricted = trustedIdentity.IsAgeRestricted
				};
				userData = new()
				{
					Username = trustedIdentity.Name,
					Id = trustedIdentity.PlayerID,
					IsStaff = trustedIdentity.IsStaff
				};
			}
			else
			{
				validateRes = new() { CanChat = true, UserID = testUserID, IsCreator = false, IsAgeRestricted = false };
				if (OS.HasFeature("offline") || (Root.Entry != null && Root.Entry.IsSoloTest))
				{
					validateRes.IsCreator = true;
					userData = new() { Username = "Player" + testUserID.ToString(), Id = testUserID, IsStaff = false };
				}
				else if (IsProd)
				{
					validateRes = await AuthenticatePlayer(userToken);
					if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;
					userData = await PolyAPI.GetUserFromID(validateRes.UserID);
					if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;
				}
				else
				{
					userData = await PolyAPI.GetUserFromID(validateRes.UserID);
					if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;
				}

				if (Root.WorldInfo.HasValue && Root.WorldInfo.Value.Creator.Type == "guild")
				{
					APIGuildInfo guildInfo = await PolyAPI.GetGuildFromID(Root.WorldInfo.Value.Creator.Id);
					if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;
					validateRes.IsCreator = guildInfo.Creator.Id == userData.Id;
				}
			}
		}
		catch (Exception e)
		{
			if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;
			PT.PrintErr("Auth failure: ", e);
			DisconnectPeer(peerID, AuthFailureMessage, DisconnectionCodeEnum.AuthFailure);
			return; // Exit early if authentication failed
		}

		if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;
		await CompletePeerAuthentication(peerID, validateRes, userData, (ClientPlatformEnum)platform, false, peerGeneration);
	}

	private async Task CompletePeerAuthentication(int peerID, APIValidateResponse validateRes, APIUserInfo userData,
		ClientPlatformEnum platform, bool hannabonBrowser, long peerGeneration)
	{
		// If no longer in the game after authentication, stop here
		if (IsShuttingDown || IsDeleted || !IsCurrentPeerAuthentication(peerID, peerGeneration)) return;

		string username = userData.Username;
		bool duplicateDeviceWaived = IsDuplicateDeviceAdmissionWaiverActive(DateTimeOffset.UtcNow);
        if (duplicateDeviceWaived && !PrepareConcurrentPlayerAdmission(peerID, peerGeneration)) return;
		// A disconnected transport can still have its lifecycle callback queued
		// while the old Player remains under Players. Give that callback a short
		// chance to retire the exact old session. A genuinely simultaneous second
		// device remains connected and is rejected below.
		if (!duplicateDeviceWaived && _players.GetPlayer(username) is Player previous)
		{
			bool previousTransportConnected = IsRetainedPlayerTransportConnected(previous);
			bool previousAdmissionIncomplete = hannabonBrowser && IsIncompleteBrowserAdmission(previous);
			bool shouldWaitForRetirement = ShouldWaitForRetiringPlayerSession(
				previousTransportConnected, previousAdmissionIncomplete);
			if (shouldWaitForRetirement)
			{
			// For retired transports, compare browser epochs or native generations
			// so peer ID reuse cannot make an old socket look live. An incomplete
			// browser admission also gets a short callback grace while its socket
			// is closing after protocol recovery.
				for (int attempt = 0; attempt < AuthWaitTimeoutSec * 4
					&& ReferenceEquals(_players.GetPlayer(username), previous); attempt++)
				{
					if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;
					bool transportStillConnected = IsRetainedPlayerTransportConnected(previous);
					bool admissionStillIncomplete = IsIncompleteBrowserAdmission(previous);
					if (!ShouldWaitForRetiringPlayerSession(transportStillConnected, admissionStillIncomplete)) break;
					// A protocol-recovery reconnect can arrive before the old socket's
					// disconnect callback. Give that callback a short bounded window;
					// if the old admission remains live, the ordinary duplicate-session
					// rejection below still applies.
					if (transportStillConnected && attempt >= BrowserAdmissionCloseGraceAttempts) break;
					await Globals.Singleton.WaitAsync(0.25f);
				}
			}
		}
		if (!IsCurrentPeerAuthentication(peerID, peerGeneration)) return;

		// Check for existing player
        if (!duplicateDeviceWaived && _players.GetPlayer(username) != null || _players.GetPlayerFromPeerID(peerID) != null)
		{
			RejectConflictingPlayerAdmission(peerID, duplicateDeviceWaived);
			return;
		}

		// Create player based on auth data

		Player plr = Globals.LoadInstance<Player>(Root)!;
		plr.PeerID = peerID;
		// Add to peer ID lookup and retain the exact transport generation which
		// authenticated this Player, even while a later connection reuses peerID.
		if (!_players.PeerIDToPlayer.TryAdd(peerID, plr))
		{
			plr.ForceDelete();
			RejectConflictingPlayerAdmission(peerID, duplicateDeviceWaived);
			return;
		}
		_playerConnectionGenerations[plr] = peerGeneration;
		plr.SetAuthenticatedUserInfo(userData);
		if (NetInstance.TryGetPeerIdentity(peerID, out NetworkPeerIdentity persistenceIdentity))
		{
			// Account IDs have a stable platform UserId. A guest's allocated
			// UserId belongs only to its signed admission session and is never
			// silently merged into an account when that browser signs in.
			plr.SetAttribute("HannabonPersistenceMode", string.IsNullOrEmpty(persistenceIdentity.AccountID) ? "guest-session" : "account");
		}
		if (hannabonBrowser) _hannabonBrowserSessionEpochs[plr] = NetInstance?.GetConnectionEpoch(peerID) ?? 0;
		plr.Name = username;
		plr.IsAdmin = userData.IsStaff;
		plr.UserRoleClass = userData.UserRoleClass ?? "";
		// Apply validation data
		plr.IsCreator = validateRes.IsCreator;
		plr.IsAgeRestricted = validateRes.IsAgeRestricted;
		plr.CanChat = validateRes.CanChat;

		plr.UserPlatform = platform;

		if (plr.IsAdmin)
		{
			// Admin chat color
			plr.ChatColor = Color.FromHtml("#DD5555");
		}
		else if (Root.PlayerDefaults.ChatColorsEnabled)
		{
			plr.ChatColor = Player.ChatColorFromUserID(userData.Id);
		}
		else
		{
			// Default chat color
			plr.ChatColor = Root.PlayerDefaults.ChatColor;
		}

		// Assign network authorties
		plr.SetNetworkAuthority(peerID, true);
		plr.NetTransformAuthority = peerID;
		if (!_players.UseServerAuthority)
		{
			// Assign property ownership if server authority mode is off
			plr.NetPropAuthority = peerID;
		}

		// Insert default character on client
		if (NetworkMode == NetworkModeEnum.Client)
		{
			Root.Insert.InitializeDefaultNPC(plr);
		}

		plr.Parent = _players;

		plr.Anchored = true;
		plr.IsReady = false;

		// Copy instances from player default
		foreach (Instance item in Root.PlayerDefaults.GetChildren())
		{
			if (item is Inventory) continue;
			NetworkedObject a = item.Clone();
			if (a is Instance i)
			{
				i.Parent = plr;
			}
		}

		PeerPreInit?.Invoke(peerID);
		if (hannabonBrowser)
		{
			SendHannabonBrowserHello(peerID);
			// Apply browser-specific authority and appearance as part of admission.
			// CompletePeerAuthentication waits for the full client-ready timeout below;
			// deferring this setup until its caller resumes leaves the admitted avatar
			// with native peer authority and no account appearance for up to 90 seconds.
			if (IsCurrentPeerConnection(peerID, peerGeneration)
				&& NetInstance!.TryGetPeerIdentity(peerID, out NetworkPeerIdentity browserIdentity)
				&& _players.GetPlayerFromPeerID(peerID) is Player browserPlayer
				&& ReferenceEquals(browserPlayer, plr))
			{
				browserPlayer.NetTransformAuthority = LocalPeerID;
				browserPlayer.SetPhysicsProcess(true);
				if (browserPlayer.PlayerMovement == null)
					browserPlayer.MovementMode = browserPlayer.MovementMode;
				// PeerID/identity is assigned by PeerPreInit; now existing viewers can
				// resolve the trusted appearance property against the new player.
				RecordHannabonBrowserProperty(browserPlayer, "HannabonAppearance", browserIdentity.AppearanceJson);
			}
		}
		else
		{
			OfferNativeTerrain(peerID);
			_nativeBootstrapStage[peerID] = 1;
			ReplicateSync.SyncPlaceToPlayer(plr);
		}

		// Connection timeout
		await Globals.Singleton.WaitAsync(ConnectTimeoutSec);
		if (IsCurrentPeerConnection(peerID, peerGeneration) && !plr.IsDeleted && !plr.IsReady)
		{
			DisconnectPeer(peerID, ConnectTimeoutMessage, DisconnectionCodeEnum.ConnectTimeout);
			try { plr.ForceDelete(); }
			finally { _hannabonBrowserSessionEpochs.Remove(plr); }
		}
	}

	// User-authorized temporary policy: December 1, 2026 is inclusive in KST.
	internal static bool IsDuplicateDeviceAdmissionWaiverActive(DateTimeOffset utcNow) =>
		utcNow < new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero);

	private void RejectConflictingPlayerAdmission(int peerID, bool waived)
	{
		// A reentrant ownership change is still an invariant failure. Never
		// overwrite a peer map or present the waived duplicate-device rejection.
		if (waived) DisconnectPeer(peerID, "Session admission changed while signing in. Please reconnect.", DisconnectionCodeEnum.NetInstanceFailure);
		else DisconnectPeer(peerID, MultipleDeviceMessage, DisconnectionCodeEnum.MultipleDeviceNotAllowed);
	}

    private bool PrepareConcurrentPlayerAdmission(int peerID, long generation)
	{
        // A shared account/name is allowed during the waiver. Peer IDs remain
        // exclusive: only an exact stale facade left by a reused transport ID
        // may retire. Never evict another live device to admit this one.
        if (IsShuttingDown || IsDeleted || !IsCurrentPeerAuthentication(peerID, generation)) return false;
        if (_players.GetPlayerFromPeerID(peerID) is Player previous)
		{
			try
			{
				long oldGeneration = _playerConnectionGenerations.GetValueOrDefault(previous);
				if (previous.PeerID == peerID && oldGeneration == generation) return false; // Already admitted by this authentication.
				if (!previous.IsDeleted && ReferenceEquals(previous.Parent, _players))
					RetireStalePlayerForAdmission(previous);
			}
			catch (Exception error)
			{
                PT.PrintErr("Stale peer facade retirement failed: ", error.Message);
				if (IsCurrentPeerAuthentication(peerID, generation))
					DisconnectPeer(peerID, "Previous session could not retire. Please reconnect.", DisconnectionCodeEnum.NetInstanceFailure);
				return false;
			}
		}
		return !IsShuttingDown && !IsDeleted && IsCurrentPeerAuthentication(peerID, generation);
	}

	private void RetireStalePlayerForAdmission(Player previous)
	{
		// This facade can outlive a reused peer ID. Retire only its identity;
		// connection-keyed queues, drag state and authority now belong to the
		// successor generation and must remain untouched.
		if (_players.PeerIDToPlayer.TryGetValue(previous.PeerID, out Player? mapped) && ReferenceEquals(mapped, previous))
			_players.PeerIDToPlayer.Remove(previous.PeerID);
		previous.ClearRemoteTouchContacts();
		_players.InvokePlayerRemoved(previous);
		previous.NetworkParent = Root.TemporaryContainer;
		_ = FlushAndDeleteRetiredPlayerAsync(previous);
	}

	internal static bool ShouldWaitForRetiringPlayerSession(bool previousTransportConnected,
		bool previousAdmissionIncomplete = false) =>
		!previousTransportConnected || previousAdmissionIncomplete;

	private bool IsIncompleteBrowserAdmission(Player player) =>
		_hannabonBrowserSessionEpochs.ContainsKey(player)
		&& _hannabonBrowserAwaitingPresentation.Contains(player.PeerID)
		&& _playerConnectionGenerations.TryGetValue(player, out long generation)
		&& generation == _peerConnectionGenerations.GetValueOrDefault(player.PeerID)
		&& IsHannabonBrowserPeer(player.PeerID);

	private bool IsRetainedPlayerTransportConnected(Player player)
	{
		if (_hannabonBrowserSessionEpochs.ContainsKey(player))
			return IsRetainedBrowserSessionTransportConnected(player);

		bool peerIDConnected = NetInstance?.IsPeerConnected(player.PeerID) ?? true;
		long retainedGeneration = _playerConnectionGenerations.GetValueOrDefault(player);
		long currentGeneration = GetPeerConnectionGeneration(player.PeerID);
		return IsSamePlayerConnection(retainedGeneration, currentGeneration, peerIDConnected);
	}

	internal static bool IsSamePlayerConnection(long retainedGeneration, long currentGeneration, bool peerIDConnected) =>
		retainedGeneration > 0 && currentGeneration > 0
			? retainedGeneration == currentGeneration && peerIDConnected
			: peerIDConnected;

	private bool IsRetainedBrowserSessionTransportConnected(Player player)
	{
		bool peerIDConnected = NetInstance?.IsPeerConnected(player.PeerID) ?? true;
		long retainedEpoch = _hannabonBrowserSessionEpochs.GetValueOrDefault(player);
		long currentEpoch = NetInstance?.GetConnectionEpoch(player.PeerID) ?? 0;
		return IsSameTransportConnection(retainedEpoch, currentEpoch, peerIDConnected);
	}

	internal static bool IsSameTransportConnection(long retainedEpoch, long currentEpoch, bool peerIDConnected) =>
		retainedEpoch > 0 && currentEpoch > 0 ? retainedEpoch == currentEpoch && peerIDConnected : peerIDConnected;


	internal long GetPeerConnectionGeneration(int peerID) => _peerConnectionGenerations.GetValueOrDefault(peerID);

	internal bool IsCurrentPlayerSession(Player? player)
	{
		if (IsShuttingDown || IsDeleted || Root.IsDeleted || player == null) return false;
		if (player.IsDeleted || !ReferenceEquals(player.Root, Root)
			|| !ReferenceEquals(Root.Players.GetPlayerFromPeerID(player.PeerID), player)) return false;

		int peerID = player.PeerID;
		// The local authority is a valid host-side owner without a transport peer.
		if (peerID == LocalPeerID) return true;
		long playerGeneration = _playerConnectionGenerations.GetValueOrDefault(player);
		if (!IsPlayerSessionGenerationCurrent(playerGeneration, GetPeerConnectionGeneration(peerID))
			|| !IsCurrentPeerConnection(peerID, playerGeneration)) return false;
		if (!IsHannabonBrowserPeer(peerID)) return true;

		long registeredEpoch = _peerTransportEpochs.GetValueOrDefault(peerID);
		long currentEpoch = NetInstance?.GetConnectionEpoch(peerID) ?? 0;
		return IsCurrentHannabonBrowserPlatformRequest(
			true, true, _hannabonBrowserSessionEpochs.GetValueOrDefault(player), registeredEpoch, currentEpoch);
	}

	internal bool IsCurrentPeerConnection(int peerID, long generation) =>
		NetInstance != null
		&& IsPeerGenerationCurrent(generation, _peerConnectionGenerations.GetValueOrDefault(peerID),
			_peerTransportEpochs.GetValueOrDefault(peerID), NetInstance.GetConnectionEpoch(peerID),
			NetInstance.IsPeerConnected(peerID));

	internal static bool IsPeerGenerationCurrent(long candidateGeneration, long currentGeneration,
		long capturedTransportEpoch, long currentTransportEpoch, bool peerConnected) =>
		candidateGeneration > 0 && candidateGeneration == currentGeneration
		&& NetworkInstance.IsConnectionEpochCurrent(capturedTransportEpoch, currentTransportEpoch)
		&& peerConnected;

	private bool IsCurrentPeerAuthentication(int peerID, long generation)
	{
		bool disconnectRequested;
		lock (_disconnectWaitGate) disconnectRequested = _disconnectWaits.Contains((peerID, generation));
		return IsAuthenticationGenerationEligible(_peerConnectionGenerations.GetValueOrDefault(peerID), generation, disconnectRequested)
			&& IsCurrentPeerConnection(peerID, generation);
	}

	internal static bool IsAuthenticationGenerationEligible(long currentGeneration, long candidateGeneration, bool disconnectRequested) =>
		candidateGeneration > 0 && currentGeneration == candidateGeneration && !disconnectRequested;

	internal bool IsAuthenticatedPeer(int peerID) =>
		_players != null && _players.GetPlayerFromPeerID(peerID) is { IsDeleted: false } player
			&& (peerID == LocalPeerID || IsPlayerSessionGenerationCurrent(
				_playerConnectionGenerations.GetValueOrDefault(player), _peerConnectionGenerations.GetValueOrDefault(peerID)));

	internal static bool IsPlayerSessionGenerationCurrent(long playerGeneration, long currentPeerGeneration) =>
		playerGeneration > 0 && currentPeerGeneration > 0 && playerGeneration == currentPeerGeneration;

	internal bool TryConsumeScriptSourceRequest(int peerID)
	{
		if (!IsServer || !IsAuthenticatedPeer(peerID)) return false;
		ulong now = Time.GetTicksMsec();
		if (!_scriptSourceRequests.TryGetValue(peerID, out var window) || now - window.WindowStart >= 1000)
			window = (now, 0);
		if (window.Count >= 20) return false;
		_scriptSourceRequests[peerID] = (window.WindowStart, window.Count + 1);
		return true;
	}

	internal bool TryAcceptServerLogRequest(int peerID)
	{
		if (!IsServer || !IsAuthenticatedPeer(peerID)) return false;
		lock (_rateLimiterLock) return _serverLogRequestsByPeer.Add(peerID);
	}

	internal bool TryConsumePlayerStatsRequest(int peerID)
	{
		if (!IsServer) return false;
		lock (_rateLimiterLock)
			return IsAuthenticatedPeer(peerID)
				&& _peerRateLimiters.TryGetValue(peerID, out RateLimiters? limits)
				&& limits.PlayerStatsRequests.TryAccept();
	}

	internal bool TryBeginNetworkEventReceive(int peerID, long generation, int byteCount, out bool startDisconnect)
	{
		startDisconnect = false;
		if (!IsServer) return true;
		const int maxBytes = 1024 * 1024;
		const int maxPerSecond = 60;
		const long maxBytesPerSecond = 4L * 1024 * 1024;
		const int maxInFlight = 16;
		lock (_rateLimiterLock)
		{
			// The transport can register a reused peer ID before its deferred
			// PeerConnected callback installs the new service generation. Reject
			// stale packets at admission without mutating either generation's state.
			if (generation <= 0 || _peerConnectionGenerations.GetValueOrDefault(peerID) != generation
				|| !IsCurrentPeerConnection(peerID, generation)) return false;
			var key = (peerID, generation);
			var state = _networkEventIngress.GetValueOrDefault(key);
			if (state.Disconnecting) return false;
			ulong now = Time.GetTicksMsec();
			if ((state.WindowStart == 0 && state.Count == 0 && state.InFlight == 0) || now - state.WindowStart >= 1000)
				state = (now, 0, 0, state.InFlight, false);
			if (!IsAuthenticatedPeer(peerID) || byteCount < 0 || byteCount > maxBytes
				|| state.Count >= maxPerSecond || byteCount > maxBytesPerSecond - state.Bytes
				|| state.InFlight >= maxInFlight)
			{
				_networkEventIngress[key] = (state.WindowStart, state.Count, state.Bytes, state.InFlight, true);
				startDisconnect = true;
				return false;
			}
			_networkEventIngress[key] = (state.WindowStart, state.Count + 1, state.Bytes + byteCount, state.InFlight + 1, false);
			return true;
		}
	}

	internal void CompleteNetworkEventReceive(int peerID, long generation)
	{
		lock (_rateLimiterLock)
		{
			var key = (peerID, generation);
			if (!_networkEventIngress.TryGetValue(key, out var state) || state.InFlight <= 0) return;
			if (state.InFlight == 1 && state.Disconnecting)
				_networkEventIngress.Remove(key);
			else
				_networkEventIngress[key] = (state.WindowStart, state.Count, state.Bytes,
					state.InFlight - 1, state.Disconnecting);
		}
	}

	private void ClearNetworkEventIngressPeerLocked(int peerID, long generation)
	{
		foreach (var key in _networkEventIngress.Keys
			.Where(key => key.PeerID == peerID && (generation <= 0 || key.Generation == generation)).ToArray())
		{
			var state = _networkEventIngress[key];
			if (state.InFlight == 0) _networkEventIngress.Remove(key);
			else _networkEventIngress[key] = (state.WindowStart, state.Count, state.Bytes, state.InFlight, true);
		}
	}

	internal bool TryConsumeReplicatedStateIngress(int peerID, bool transform, out bool startDisconnect)
	{
		startDisconnect = false;
		if (!IsServer) return true;
		lock (_rateLimiterLock)
		{
			if (!IsAuthenticatedPeer(peerID) || !_peerRateLimiters.TryGetValue(peerID, out RateLimiters? limits))
			{
				startDisconnect = true;
				return false;
			}
			SlidingWindowRateLimiter limiter = transform ? limits.TransformIngress : limits.PropertyIngress;
			if (limiter.TryAccept()) return true;
			if (!limits.ReplicationIngressDisconnecting)
			{
				limits.ReplicationIngressDisconnecting = true;
				startDisconnect = true;
			}
			return false;
		}
	}

	internal bool TryBeginRemoteFunctionReceive(int peerID, long generation, int byteCount, out bool startDisconnect)
	{
		startDisconnect = false;
		if (!IsServer) return false;
		const int maxPayloadBytes = 1024 * 1024;
		const int maxPerPeer = 16;
		const int maxGlobal = 256;
		lock (_remoteFunctionIngressGate)
		{
			if (generation <= 0 || _peerConnectionGenerations.GetValueOrDefault(peerID) != generation) return false;
			var key = (peerID, generation);
			var state = _remoteFunctionIngress.GetValueOrDefault(key);
			if (state.Disconnecting) return false;
			if (!IsAuthenticatedPeer(peerID) || byteCount < 0 || byteCount > maxPayloadBytes
				|| state.InFlight >= maxPerPeer || _remoteFunctionIngressCount >= maxGlobal)
			{
				_remoteFunctionIngress[key] = (state.InFlight, true);
				startDisconnect = peerID > 1;
				return false;
			}
			_remoteFunctionIngress[key] = (state.InFlight + 1, false);
			_remoteFunctionIngressCount++;
			return true;
		}
	}

	internal void CompleteRemoteFunctionReceive(int peerID, long generation)
	{
		lock (_remoteFunctionIngressGate)
		{
			var key = (peerID, generation);
			if (!_remoteFunctionIngress.TryGetValue(key, out var state) || state.InFlight <= 0) return;
			_remoteFunctionIngressCount--;
			if (state.InFlight == 1 && state.Disconnecting) _remoteFunctionIngress.Remove(key);
			else _remoteFunctionIngress[key] = (state.InFlight - 1, state.Disconnecting);
		}
	}

	private void ClearRemoteFunctionIngressPeer(int peerID)
	{
		lock (_remoteFunctionIngressGate)
		{
			foreach (var key in _remoteFunctionIngress.Keys.Where(key => key.PeerID == peerID).ToArray())
			{
				var state = _remoteFunctionIngress[key];
				// Callback tasks do not accept cancellation tokens. Keep their slots
				// charged after disconnect so reconnecting cannot detach unlimited
				// long-running script callbacks from the global cap.
				if (state.InFlight == 0) _remoteFunctionIngress.Remove(key);
				else _remoteFunctionIngress[key] = (state.InFlight, true);
			}
		}
	}

	private void ConnectedToServer()
	{
		PT.Print("Connected to server");
		ClientConnected = true;
		ClientConnectedToServer?.Invoke();
		placeReplicationStartTime = Time.GetTicksMsec();
	}

	private void ConnectionFailed(NetworkInstance.NetInstanceErrorEnum netInstanceError)
	{
		PT.Print("NetInstance Failure");
		string errMsg = "Network Instance Failure";
		if (_netInstanceErrorMessages.TryGetValue(netInstanceError, out var preMsg))
		{
			errMsg = preMsg;
		}
		DisconnectSelf(errMsg, DisconnectionCodeEnum.NetInstanceFailure);
	}

	private void ServerDisconnected()
	{
		ClientConnected = false;
		// wait one frame in case of disconnected due to other reasons
		Callable.From(() =>
		{
			if (!IsDisconnected)
			{
				PT.Print("Disconnected from server");
				DisconnectSelf("Disconnected from server", DisconnectionCodeEnum.Unknown);
			}
		}).CallDeferred();
	}

	private void OnServerStarted()
	{
		PT.Print("Polytoria Server Started");
		if (IsProd)
		{
			_ = PolyServerAPI.LogServerEvent(ServerEventType.ServerStarted);
		}
		ServerStarted?.Invoke();
	}

	public async void ShutdownServer()
	{
		if (IsShuttingDown) return;
		IsShuttingDown = true;
		CancelAllHannabonBrowserClientInvocations("Network service shut down during InvokeClient.");

		try
		{
			if (IsProd)
			{
				await PolyServerAPI.LogServerEvent(ServerEventType.ServerStopped);
			}
		}
		catch (Exception ex)
		{
			PT.PrintErr("Failed to report server shutdown: ", ex);
		}
		finally
		{
			Globals.Singleton.Quit();
		}
	}

	private static void OnSessionStarted()
	{
		PT.Print("Polytoria Network session started");
	}

	public static async Task<APIValidateResponse> AuthenticatePlayer(string token)
	{
		return await PolyServerAPI.ValidatePlayer(token);
	}

	/// <summary>
	/// Called by World Replication when transform is ready
	/// </summary>
	internal void NetWorldSyncd()
	{
		if (IsPlaceReplicationDone)
		{
			return;
		}
		IsPlaceReplicationDone = true;

		InitNodes();

		PT.Print("[Client] World Replicated");
		if (_nativeTerrainOffered)
		{
			_nativeTerrainAdmitting = true;
			_nativeTerrainAdmissionDeadline = Time.GetTicksMsec() + (ulong)(ConnectTimeoutSec * 1000);
			SetProcess(true);
			RpcId(1, nameof(NetBeginNativeTerrain));
		}
		else
		{
			RpcId(1, nameof(NetReqAllTransform));
		}
	}

	/// <summary>
	/// Called by TransformSync when transform is ready
	/// </summary>
	internal void NetTransformSyncd()
	{
		if (IsTransformReplicateDone)
		{
			return;
		}
		IsTransformReplicateDone = true;
		PT.Print("[Client] Transform Replicated");

		// Request for Localplayer
		if (_players != null)
		{
			RpcId(1, nameof(NetReqAllScripts));
		}
		else
		{
			DisconnectSelf("INTERNAL BUG: Players not found, at transform sync flow", DisconnectionCodeEnum.PlayersNotFound);
		}
	}

	/// <summary>
	/// Called by ClientScriptSync when scripts is ready
	/// </summary>
	internal void NetScriptSyncd()
	{
		if (IsClientScriptReplicateDone)
		{
			return;
		}
		IsClientScriptReplicateDone = true;

		IsReplicationDone = true;

		PT.Print("[Client] Script Replicated");
		ClientWorldReady?.Invoke();

		PT.Print("[Client] Replication done in: ", (Time.GetTicksMsec() - placeReplicationStartTime) / 1000, "s");

		// Request for Localplayer
		if (_players != null)
		{
			_players.ReqLocalPlayer();
		}
		else
		{
			DisconnectSelf("INTERNAL BUG: Players not found, at script sync flow", DisconnectionCodeEnum.PlayersNotFound);
		}
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetReqAllTransform()
	{
		int peerID = RemoteSenderId;
		if (!IsServer || _nativeBootstrapStage.GetValueOrDefault(peerID) != 1
			|| _players.GetPlayerFromPeerID(peerID) is not { IsDeleted: false }) return;
		_nativeBootstrapStage[peerID] = 2;
		TransformSync.SyncAllTransformToPeer(peerID);
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetReqAllScripts()
	{
		int peerID = RemoteSenderId;
		if (!IsServer || _nativeBootstrapStage.GetValueOrDefault(peerID) != 2
			|| _players.GetPlayerFromPeerID(peerID) is not { IsDeleted: false }) return;
		_nativeBootstrapStage[peerID] = 3;
		ScriptSync.SyncScriptsToPeer(peerID);
	}

	// Emit when localplayer is ready
	public void OnLocalPlayerReady()
	{
		if (Globals.IsInGDEditor)
		{
			DisplayServer.WindowSetTitle($"Polytoria - Client [{LocalPeerID}]");
		}

		Rpc(nameof(NetPlayerReportReady));
	}

	// Emit when player reports itself as ready
	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable, CallLocal = true, AllowToServerOnly = false)]
	private void NetPlayerReportReady()
	{
		int peerID = RemoteSenderId;
		Player? plr = Root.Players.GetPlayerFromPeerID(peerID);
		if (IsServer && !IsHannabonBrowserPeer(peerID)
			&& (_nativeBootstrapStage.GetValueOrDefault(peerID) != 3 || plr == null)) return;

		if (plr != null && !plr.IsReady)
		{
			ActivePeerIDs.Remove(peerID);
			ActivePeerIDs.Add(peerID);

			if (IsServer)
			{
				plr.IsReady = true;
				plr.Anchored = false;
				plr.Respawn();
				Root.Players.InvokePlayerAdded(plr);
				RpcId(peerID, nameof(NetRecvReportReady));
			}
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRecvReportReady()
	{
		ClientReady?.Invoke();

		// Dispatch run client scripts
		try
		{
			Root.DispatchClientScriptRun();
		}
		catch (Exception ex)
		{
			PT.PrintErr(ex);
		}
	}

	// Check authority (if is server/authority, return true)
	public static bool CheckAuthority(int peerID, int authorityID)
	{
		if (Globals.CurrentAppEntry != Globals.AppEntryEnum.Client) { return true; }
		return peerID == 1 || peerID == authorityID;
	}

	[MemoryPackable]
	public partial struct NetReplicateData() : IEquatable<NetReplicateData>
	{
		[JsonInclude] public string Name = null!;
		[JsonInclude] public string ClassName = null!;
		[JsonInclude] public string NodePath = null!;
		[JsonInclude] public string ParentNodePath = null!;
		[JsonInclude] public string ParentNodeID = null!;
		[JsonInclude] public int Authority;
		[JsonInclude] public string NetworkID = "";
		[JsonInclude] public NetPropReplicateData[] Props = [];
		[JsonInclude] public bool IsSyncOnce = false;
		[JsonInclude] public int Index = 0;
		[JsonInclude] public int Sequence = 0;

		public override readonly bool Equals(object? obj)
		{
			return obj is NetReplicateData n && Equals(n);
		}

		public readonly bool Equals(NetReplicateData other) => NetworkID == other.NetworkID;

		public override readonly int GetHashCode()
		{
			return NetworkID.GetHashCode();
		}

		public static bool operator ==(NetReplicateData left, NetReplicateData right)
		{
			return left.Equals(right);
		}

		public static bool operator !=(NetReplicateData left, NetReplicateData right)
		{
			return !(left == right);
		}
	}

	[MemoryPackable]
	public partial struct NetPropReplicateData()
	{
		[JsonInclude] public string Name = null!;
		[JsonInclude] public byte[] ValueRaw = null!;
		[JsonInclude] public long Sequence = 0;
	}

	[MemoryPackable]
	public partial class NetPropNetworkedObjectRef
	{
		[JsonInclude] public string NetID = null!;
		[MemoryPackIgnore]
		[JsonIgnore]
		public PropSyncProp? TargetProp;
	}

	[MemoryPackable]
	public partial struct NetBatchTransformData()
	{
		[JsonInclude]
		public string NetID = null!;
		[JsonInclude]
		public byte[] Value = null!;
	}

	[MemoryPackable]
	public partial struct NetBatchScriptData()
	{
		[JsonInclude]
		public string NetID = null!;
		[JsonInclude]
		public byte[] Bytecode = null!;
	}

	public enum DisconnectionCodeEnum
	{
		Unknown,
		ConnectionFailure,
		ConnectionTimeout,
		Kicked,
		UserTerminated,
		AuthFailure,
		MultipleDeviceNotAllowed,
		NetworkModeMismatch,
		PlayerNotFound,
		PlayersNotFound,
		DatamodelGone,
		StatusFetchFailure,
		Teleport,
		AuthTimeout,
		AFK,
		ConnectTimeout,
		IntegrityFail,
		NetInstanceFailure
	}

	public enum NetworkModeEnum
	{
		Client,
		Creator,
		Renderer
	}

	[ScriptEnum]
	public enum ClientPlatformEnum
	{
		Desktop,
		Mobile,
		VR
	}

	private class RateLimiters
	{
		public SlidingWindowRateLimiter Reliable = new(MaxBroadcastPacketPerSec, TimeSpan.FromSeconds(1));
		public SlidingWindowRateLimiter Unreliable = new(MaxBroadcastPacketPerSec, TimeSpan.FromSeconds(1));
		public SlidingWindowRateLimiter TransformIngress = new(1200, TimeSpan.FromSeconds(1));
		public SlidingWindowRateLimiter PropertyIngress = new(1200, TimeSpan.FromSeconds(1));
		public SlidingWindowRateLimiter PlayerStatsRequests = new(128, TimeSpan.FromSeconds(1));
		public bool ReplicationIngressDisconnecting;
	}
}
