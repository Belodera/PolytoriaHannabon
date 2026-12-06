// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Polytoria.Networking;

/// <summary>
/// ENet network instance
/// </summary>
public class NetworkInstance
{
	private const float SilenceTimeoutSeconds = 5.0f;
	private const int DataChannelAuthTimeoutMs = 10000;
	private const ENetConnection.CompressionMode CompressionMode = ENetConnection.CompressionMode.Fastlz;
	private const int BandwidthInLimit = 0;
	private const int BandwidthOutLimit = 30 * 1024;
	private const int BandwidthPerPlayer = 200 * 1024; // 200 KB/s per player
	private long _lastMessageTimestamp = Stopwatch.GetTimestamp();
	private readonly Dictionary<int, string> _dataServerTokens = [];

	private const int DefaultCapacity = 67;
	private const int DefaultPort = 21441;
	private const int PollIntervalMs = 5;
	private const int MaxActionsPerPoll = 256;
	private const int MaxWebSocketPeerRotationsPerPoll = 16;
	private const int MaxQueuedNetworkActions = 8192;
	private const long MaxQueuedNetworkBytes = 8L * 1024 * 1024;
	// A full Roblox world snapshot can be tens of megabytes. Godot's default
	// WebSocket send buffer is not a transport queue: PutPacket drops packets
	// with ERR_OUT_OF_MEMORY when we enqueue the snapshot in one burst.
	private const int HannabonWebSocketOutboundBytes = 4 * 1024 * 1024;
	// Native clients receive the initial world as one reliable packet. Godot's
	// default inbound WebSocket buffer closes larger snapshots with close code
	// 1009 (Message too big), leaving the client stuck on "Downloading world".
	private const int HannabonWebSocketInboundBytes = 64 * 1024 * 1024;
	private const int HannabonWebSocketHighWaterBytes = 512 * 1024;
	private const int MaxInboundEventsBeforeActions = 256;
	private const int MaxInboundPacketsBeforeActions = 256;
	private const int MaxInboundEventsPerPoll = 256;
	private const int MaxInboundPacketsPerPoll = 256;
	private const int MaxMainThreadEventsPerDrain = 128;
	private const int WebSocketInboundHighWaterEvents = 1024;

	private readonly ENetConnection _peer;
	private WebSocketMultiplayerPeer? _webSocketPeer;
	private NetworkTransport _transport = NetworkTransport.Enet;
	private readonly ConcurrentDictionary<int, byte> _webSocketPeerIds = [];
	private readonly ConcurrentDictionary<int, WebSocketPeer> _webSocketServerSockets = [];
	private readonly ConcurrentDictionary<int, NetworkPeerIdentity> _peerIdentities = [];
	private bool _webSocketClientConnected;
	private bool _webSocketClientClosed;
	private WebSocketPeer? _webSocketClientSocket;
	private readonly HashSet<int> _webSocketBackpressuredPeers = [];

	private readonly NetworkEventQueue<PendingNetworkAction> _actionQueue = new(MaxQueuedNetworkActions, MaxQueuedNetworkBytes, maxControlCount: 256, maxControlBytes: 1024 * 1024);
	private readonly ConcurrentDictionary<int, long> _overflowedPeerIds = [];
	internal readonly ConcurrentDictionary<int, ENetPacketPeer> IdToPeer = [];
	internal readonly ConcurrentDictionary<ENetPacketPeer, int> PeerToId = [];

	private readonly NetworkEventQueue<DeferredNetworkEvent> _mainThreadEventQueue = new(8192, 64L * 1024 * 1024);
	private readonly ConcurrentDictionary<int, byte> _overloadedPeerIDs = [];
	private int _mainThreadDrainScheduled = 0;
	private Task? _networkTask;
	private volatile bool _isSilence;

	public ICollection<int> PeerIds =>
		_transport == NetworkTransport.WebSocket ? _webSocketPeerIds.Keys : IdToPeer.Keys;

	private int _peerCounter = 1;

	public event Action<int>? PeerConnected;
	public event Action<int>? PeerDisconnected;
	public event Action<int, long>? PeerConnectedWithEpoch;
	public event Action<int, long>? PeerDisconnectedWithEpoch;
	public event Action? ClientConnected;
	public event Action? ClientDisconnected;
	public event Action<NetInstanceErrorEnum>? ClientError;
	public event MessageReceivedHandler? MessageReceived;
	public event ContextMessageReceivedHandler? MessageReceivedWithContext;
	private readonly ConcurrentDictionary<int, NetworkMessageContext> _peerMessageContexts = [];
	private long _nextMessageConnectionEpoch;

	public bool IsSilence => _isSilence;
	public bool IsServer { get; private set; } = false;
	private volatile bool _shutdownd = false;

	public NetworkInstance()
	{
		_peer = new();
	}

	public void CreateServer(int port = DefaultPort, int maxChannels = 3)
	{
		Error e = _peer.CreateHostBound("*", port, DefaultCapacity, maxChannels);
		if (e != Error.Ok)
			throw new NetworkException($"Couldn't create host: {e}");
		_peer.Compress(CompressionMode);

		IsServer = true;

		PostPeerCreate();
	}

	public void CreateWebSocketServer(int port = DefaultPort)
	{
		_transport = NetworkTransport.WebSocket;
		_webSocketPeer = new WebSocketMultiplayerPeer
		{
			SupportedProtocols = [HannabonWebSocketProtocol],
			InboundBufferSize = HannabonWebSocketInboundBytes,
			OutboundBufferSize = HannabonWebSocketOutboundBytes
		};
		_webSocketPeer.PeerConnected += OnWebSocketServerPeerConnected;
		_webSocketPeer.PeerDisconnected += OnWebSocketServerPeerDisconnected;
		Error error = _webSocketPeer.CreateServer(port, "127.0.0.1");
		if (error != Error.Ok) throw new NetworkException($"Couldn't create WebSocket host: {error}");
		IsServer = true;
		PostPeerCreate();
	}

	public Task CreateClient(string address, int port, int maxChannels = 3)
	{
		Error e = _peer.CreateHost(DefaultCapacity, maxChannels);
		if (e != Error.Ok)
			throw new NetworkException($"Couldn't create client host: {e}");
		_peer.BandwidthLimit(BandwidthInLimit, BandwidthOutLimit);
		_peer.Compress(CompressionMode);

		if (_peer.ConnectToHost(address, port) == null)
			throw new NetworkException($"Couldn't connect to {address}:{port}.");

		PostPeerCreate();
		return Task.CompletedTask;
	}

	public Task CreateWebSocketClient(string url)
	{
		_transport = NetworkTransport.WebSocket;
		_webSocketPeer = new WebSocketMultiplayerPeer
		{
			SupportedProtocols = [HannabonWebSocketProtocol],
			InboundBufferSize = HannabonWebSocketInboundBytes
		};
		Error error = _webSocketPeer.CreateClient(url);
		if (error != Error.Ok) throw new NetworkException($"Couldn't create WebSocket client: {error}");
		PostPeerCreate();
		return Task.CompletedTask;
	}

	/// <summary>
	/// Adapt server bandwidth to player count
	/// </summary>
	/// <param name="_">used to be player count</param>
	public void AdaptBandwidth(int _)
	{
		if (_transport == NetworkTransport.WebSocket) return;
		// TODO: TEMP FIX, unlimit out bandwidth
		_peer.BandwidthLimit(0, 0);
	}

	private void PostPeerCreate()
	{
		_networkTask = Task.Run(NetworkLoop);
	}

	internal bool VerifyDataServerToken(int peerID, string token)
	{
		if (_dataServerTokens.TryGetValue(peerID, out var val))
		{
			if (val == token)
			{
				// DataServer Token success, remove the token too
				_dataServerTokens.Remove(peerID);
				return true;
			}
		}
		return false;
	}

	public ENetPacketPeer? GetPacketPeerFromId(int id)
	{
		if (IdToPeer.TryGetValue(id, out ENetPacketPeer? p))
		{
			return p;
		}
		return null;
	}

	public void SendMessage(int targetID, byte[] data, TransferMode transferMode, int transferChannel = 0)
	{
		if (_shutdownd) return;
		EnqueueAction(PendingNetworkAction.Send(targetID, data, transferMode, transferChannel, CaptureTargetConnectionEpoch(targetID)));
	}

	internal bool SendMessageForConnection(int targetID, byte[] data, TransferMode transferMode,
		long expectedConnectionEpoch, int transferChannel = 0)
	{
		if (_shutdownd || !IsConnectionEpochCurrent(expectedConnectionEpoch, GetConnectionEpoch(targetID))) return false;
		return EnqueueAction(PendingNetworkAction.Send(targetID, data, transferMode, transferChannel, expectedConnectionEpoch));
	}

	public void DisconnectPeer(int targetID, bool force = false)
	{
		if (_shutdownd) return;
		// A raw transport close otherwise loses the initiating path before the
		// main-thread disconnect callback runs. Record metadata, never payloads.
		var caller = new StackTrace(1, false).GetFrame(0)?.GetMethod();
		PT.Print($"HANNABON_TRANSPORT_DISCONNECT_REQUEST peer={targetID} force={force} caller={caller?.DeclaringType?.FullName}.{caller?.Name}");
		EnqueueAction(PendingNetworkAction.Disconnect(targetID, force, CaptureTargetConnectionEpoch(targetID)));
	}

	public void Shutdown()
	{
		if (_shutdownd) return;
		_shutdownd = true;

		try
		{
			if (_networkTask is { } networkTask && !networkTask.Wait(1000))
			{
				GD.PushError("Network loop did not stop within one second; deferring peer teardown until it exits.");
				_ = networkTask.ContinueWith(_ => CompleteShutdown(), TaskScheduler.Default);
				return;
			}
		}
		catch (AggregateException ex)
		{
			GD.PushError("Network loop shutdown error: ", ex.Flatten());
		}

		CompleteShutdown();
	}

	private void CompleteShutdown()
	{
		try
		{
			if (_transport == NetworkTransport.WebSocket)
			{
				if (_webSocketPeer is not null && GodotObject.IsInstanceValid(_webSocketPeer))
				{
					_webSocketPeer.Close();
					_webSocketPeer.Dispose();
				}
			}
			else foreach ((_, ENetPacketPeer pk) in IdToPeer)
			{
				if (GodotObject.IsInstanceValid(pk)) pk.PeerDisconnect();
			}
			if (_transport == NetworkTransport.Enet && GodotObject.IsInstanceValid(_peer))
			{
				_peer.Flush();
				_peer.Destroy();
			}
		}
		finally
		{
			_webSocketClientSocket = null;
			_actionQueue.Clear();
			ClearMainThreadEventQueue();
			IdToPeer.Clear();
			PeerToId.Clear();
			_dataServerTokens.Clear();
			_webSocketPeerIds.Clear();
			_webSocketServerSockets.Clear();
			_peerIdentities.Clear();
			_peerMessageContexts.Clear();
			_overloadedPeerIDs.Clear();
			_overflowedPeerIds.Clear();
			PeerConnected = null;
			PeerDisconnected = null;
			PeerConnectedWithEpoch = null;
			PeerDisconnectedWithEpoch = null;
			ClientConnected = null;
			ClientDisconnected = null;
			ClientError = null;
			MessageReceived = null;
			MessageReceivedWithContext = null;
		}
	}

	internal bool HasNativeRpcBroadcastRecipients()
	{
		if (_shutdownd) return false;
		if (!IsServer || _transport != NetworkTransport.WebSocket) return true;
		foreach (var peer in _webSocketPeerIds)
			if (!IsHannabonBrowserRuntimePeer(peer.Key)) return true;
		return false;
	}

	public void BroadcastMessage(byte[] data, TransferMode transferMode, int transferChannel = 0, int[]? except = null)
	{
		if (_shutdownd) return;
		// Native replication broadcasts share this transport with browser peers.
		// Browser state has its own encoder; do not route native RPC bytes to it.
		if (_transport == NetworkTransport.WebSocket)
		{
			foreach (int peerID in _webSocketPeerIds.Keys)
				if ((except is null || Array.IndexOf(except, peerID) < 0)
					&& (!IsServer || !IsHannabonBrowserRuntimePeer(peerID) || IsHannabonBrowserPayload(data)))
					EnqueueAction(PendingNetworkAction.Send(peerID, data, transferMode, transferChannel, CaptureTargetConnectionEpoch(peerID)));
			return;
		}
		EnqueueAction(PendingNetworkAction.Broadcast(data, transferMode, transferChannel, except));
	}

	internal void BroadcastMessageExcept(byte[] data, TransferMode transferMode, int transferChannel, int except)
	{
		if (_shutdownd) return;
		if (_transport == NetworkTransport.WebSocket)
		{
			foreach (int peerID in _webSocketPeerIds.Keys)
				if (peerID != except
					&& (!IsServer || !IsHannabonBrowserRuntimePeer(peerID) || IsHannabonBrowserPayload(data)))
					EnqueueAction(PendingNetworkAction.Send(peerID, data, transferMode, transferChannel, CaptureTargetConnectionEpoch(peerID)));
			return;
		}
		EnqueueAction(PendingNetworkAction.BroadcastExcept(data, transferMode, transferChannel, except));
	}

	private bool EnqueueAction(PendingNetworkAction action)
	{
		long bytes = action.Data?.LongLength ?? 0;
		if (_actionQueue.TryEnqueue(action, bytes, control: action.Kind == NetworkActionKind.Disconnect)) return true;
		if (action.Kind == NetworkActionKind.Send || action.Kind == NetworkActionKind.Disconnect)
			MarkOutboundOverflow(action.TargetID, action.TargetConnectionEpoch);
		else
			foreach (int peerID in _transport == NetworkTransport.WebSocket ? _webSocketPeerIds.Keys : IdToPeer.Keys)
				MarkOutboundOverflow(peerID, CaptureTargetConnectionEpoch(peerID));
		return false;
	}

	private void MarkOutboundOverflow(int peerID, long connectionEpoch) =>
		_overflowedPeerIds.AddOrUpdate(peerID, connectionEpoch,
			(_, existing) => NewestOverflowEpoch(existing, connectionEpoch));

	private long CaptureTargetConnectionEpoch(int peerID) =>
		IsServer && _peerMessageContexts.TryGetValue(peerID, out NetworkMessageContext context)
			? context.ConnectionEpoch
			: 0;

	private bool IsCurrentConnectionEpoch(int peerID, long connectionEpoch) =>
		connectionEpoch > 0 && _peerMessageContexts.TryGetValue(peerID, out NetworkMessageContext current)
			&& IsConnectionEpochCurrent(connectionEpoch, current.ConnectionEpoch);

	internal static bool IsConnectionEpochCurrent(long actionEpoch, long currentEpoch) =>
		actionEpoch > 0 && actionEpoch == currentEpoch;

	internal static bool IsExpectedConnectionEpochCurrent(long expectedEpoch, long registeredEpoch, long currentEpoch) =>
		expectedEpoch > 0 && expectedEpoch == registeredEpoch && expectedEpoch == currentEpoch;

	internal static long NewestOverflowEpoch(long existingEpoch, long candidateEpoch) =>
		Math.Max(existingEpoch, candidateEpoch);

	internal long GetConnectionEpoch(int peerID) =>
		_peerMessageContexts.TryGetValue(peerID, out NetworkMessageContext context) ? context.ConnectionEpoch : 0;

	private bool TryDequeueAction(out PendingNetworkAction action)
		=> _actionQueue.TryDequeue(out action);

	private void NetworkLoop()
	{
		while (true)
		{
			if (_shutdownd) return;
			if (_transport == NetworkTransport.Enet && !GodotObject.IsInstanceValid(_peer)) return;
			if (_transport == NetworkTransport.WebSocket && (_webSocketPeer is null || !GodotObject.IsInstanceValid(_webSocketPeer))) return;
			try
			{
				if (_transport == NetworkTransport.WebSocket) ProcessWebSocketNetwork();
				else ProcessNetwork();
				ProcessOutboundOverflows();
				ProcessActionQueue();
				CheckSilence();
			}
			catch (Exception ex)
			{
				GD.PushError(ex);
			}
			if (_actionQueue.IsEmpty)
			{
				Thread.Sleep(PollIntervalMs);
			}
		}
	}

	public double PopStatistic(ENetConnection.HostStatistic hs)
	{
		if (_transport == NetworkTransport.WebSocket) return 0;
		if (_shutdownd || !GodotObject.IsInstanceValid(_peer)) return 0;
		return _peer.PopStatistic(hs);
	}

	private void ProcessNetwork()
	{
		// ENet Service must continue running to acknowledge traffic and detect
		// disconnects. The mailbox rejects overload explicitly instead of parking it.
		int processedEvents = 0;
		int processedPackets = 0;
		int eventsThisPoll = 0;
		int packetsThisPoll = 0;
		while (true)
		{
			using Godot.Collections.Array serviceData = _peer.Service();
			ENetConnection.EventType eventType = (ENetConnection.EventType)(int)serviceData[0];
			if (eventType == ENetConnection.EventType.None)
				break;
			ENetPacketPeer? fromPeer = (ENetPacketPeer?)serviceData[1];
			int peerID = 0;
			if (fromPeer != null)
			{
				if (PeerToId.TryGetValue(fromPeer, out int p))
				{
					peerID = p;
				}
			}

			if (eventType == ENetConnection.EventType.Connect)
			{
				if (fromPeer == null) { PT.PrintWarn("Connect received but peer is null, return"); return; }

				if (!IsServer)
				{
					peerID = 1;
				}
				else
				{
					_peerCounter++;
					peerID = _peerCounter;
				}

				IdToPeer[peerID] = fromPeer;
				PeerToId[fromPeer] = peerID;
				RegisterMessageConnection(peerID, browserRuntime: false);

				if (IsServer)
				{
					EnqueueEvent(DeferredNetworkEvent.PeerConnected(peerID, GetConnectionEpoch(peerID)));
				}
				else
				{
					EnqueueEvent(DeferredNetworkEvent.ClientConnected());
				}
			}
			else if (eventType == ENetConnection.EventType.Disconnect)
			{
				if (fromPeer == null) { PT.PrintWarn("Disconnect received but peer is null, return"); return; }
				HandlePeerDisconnected(peerID, fromPeer);
			}
			else if (eventType == ENetConnection.EventType.Receive)
			{
				Interlocked.Exchange(ref _lastMessageTimestamp, Stopwatch.GetTimestamp());
				if (fromPeer == null) { PT.PrintWarn("Message received but peer is null, return"); return; }
				while (fromPeer.GetAvailablePacketCount() > 0 && packetsThisPoll < MaxInboundPacketsPerPoll)
				{
					int pkf = fromPeer.GetPacketFlags();
					TransferMode m = pkf switch
					{
						(int)ENetPacketPeer.FlagReliable => TransferMode.Reliable,
						(int)ENetPacketPeer.FlagUnreliableFragment => TransferMode.UnreliableOrdered,
						(int)ENetPacketPeer.FlagUnsequenced => TransferMode.Unreliable,
						_ => TransferMode.Unreliable,
					};
					byte[] data = fromPeer.GetPacket();

					EnqueueEvent(DeferredNetworkEvent.MessageReceived(peerID, data, m));
					processedPackets++;
					packetsThisPoll++;
					if (processedPackets >= MaxInboundPacketsBeforeActions)
					{
						ProcessActionQueue();
						processedPackets = 0;
					}
				}
			}
			else if (eventType == ENetConnection.EventType.Error)
			{
				PT.PrintErr("Client error");
				EnqueueEvent(DeferredNetworkEvent.ClientError(NetInstanceErrorEnum.NetworkError));
			}
			else if (eventType == ENetConnection.EventType.None) return;

			processedEvents++;
			eventsThisPoll++;
			if (processedEvents >= MaxInboundEventsBeforeActions)
			{
				ProcessActionQueue();
				processedEvents = 0;
			}

			// Yield back to the poll loop after a bounded slice. Unread ENet packets
			// remain on the peer and are picked up on the next service pass.
			if (eventsThisPoll >= MaxInboundEventsPerPoll || packetsThisPoll >= MaxInboundPacketsPerPoll)
				return;

		}
	}

	private void CheckSilence()
	{
		// An idle WebSocket room can legitimately send no gameplay packets.
		// Its control frames and connection state are handled by the peer.
		if (IsServer || _transport == NetworkTransport.WebSocket) return;

		long lastTimestamp = Interlocked.Read(ref _lastMessageTimestamp);
		bool currentlySilent = NetworkSilenceTimeout.HasElapsed(lastTimestamp, Stopwatch.GetTimestamp(), SilenceTimeoutSeconds);

		if (currentlySilent != _isSilence)
		{
			_isSilence = currentlySilent;
			if (_isSilence)
			{
				PT.PrintErr("[!] Network connection has gone silent");
			}
			else
			{
				PT.Print("[i] Network connection resumed.");
			}
		}
	}

	private void ProcessActionQueue()
	{
		int queuedAtStart = Math.Min(MaxActionsPerPoll, _actionQueue.Count);
		if (queuedAtStart == 0) return;
		_webSocketBackpressuredPeers.Clear();
		int dequeued = 0;
		int peerRotations = 0;
		for (int processed = 0; processed < queuedAtStart && _actionQueue.TryPeek(out PendingNetworkAction next); processed++)
		{
			// Drop stale server sends before browser backpressure checks so a
			// retired peer's queue cannot throttle a replacement using the same ID.
			if ((next.Kind is NetworkActionKind.Send or NetworkActionKind.Disconnect) && IsServer
				&& !IsCurrentConnectionEpoch(next.TargetID, next.TargetConnectionEpoch))
			{
				if (TryDequeueAction(out _)) dequeued++;
				continue;
			}
			if (_transport == NetworkTransport.WebSocket && next.Kind == NetworkActionKind.Send
				&& _webSocketBackpressuredPeers.Contains(next.TargetID))
			{
				// This peer's eligible segment has already been rotated this poll.
				// The other currently queued actions were moved ahead of it; stop
				// here instead of rescanning/rotating the same blocked segment.
				break;
			}
			if (_transport == NetworkTransport.WebSocket && IsHannabonWebSocketBackpressured(next))
			{
				if (peerRotations >= MaxWebSocketPeerRotationsPerPoll) break;
				_webSocketBackpressuredPeers.Add(next.TargetID);
				peerRotations++;
				RotateWebSocketAction(next.TargetID);
				continue;
			}
			if (_transport == NetworkTransport.WebSocket)
			{
				try
				{
					// Do not dequeue an ordered browser snapshot chunk until
					// Godot accepted it. A full native socket buffer must retry the
					// same action, not silently skip to snapshot.end.
					if (!ProcessWebSocketAction(next))
					{
						if (peerRotations >= MaxWebSocketPeerRotationsPerPoll) break;
						_webSocketBackpressuredPeers.Add(next.TargetID);
						peerRotations++;
						RotateWebSocketAction(next.TargetID);
						continue;
					}
				}
				catch (Exception ex)
				{
					GD.PushError("Error processing queued WebSocket action: ", ex);
					if (next.Kind == NetworkActionKind.Send && IsHannabonBrowserRuntimePeer(next.TargetID))
						MarkOutboundOverflow(next.TargetID, next.TargetConnectionEpoch);
					else if (next.Kind == NetworkActionKind.Send)
						DisconnectWebSocketPeerAfterSendFailure(next.TargetID);
				}
				if (TryDequeueAction(out _)) dequeued++;
				continue;
			}
			if (!TryDequeueAction(out PendingNetworkAction action)) break;
			dequeued++;
			try
			{
				if (action.Kind == NetworkActionKind.Broadcast)
				{
					foreach ((int id, ENetPacketPeer broadcastPeer) in IdToPeer)
					{
						bool isExcluded = id == action.ExceptPeer ||
							action.ExceptPeers is not null && Array.IndexOf(action.ExceptPeers, id) >= 0;
						if (isExcluded || !broadcastPeer.IsActive()) continue;
						try
						{
							Error error = broadcastPeer.Send(action.TransferChannel, action.Data!, (int)action.TransferMode);
							if (ShouldDisconnectEnetPeerAfterSendError(error))
								DisconnectEnetPeerAfterSendError(id, broadcastPeer, error);
						}
						catch (Exception ex)
						{
							GD.PushError("Broadcast send failed for peer ", id, ": ", ex);
							DisconnectEnetPeerAfterSendError(id, broadcastPeer, Error.Failed);
						}
					}
					continue;
				}

				ENetPacketPeer? peer = GetPacketPeerFromId(action.TargetID);
				if (peer == null)
				{
					GD.PushWarning(action.TargetID, " doesn't exist");
					continue;
				}

				if (action.Kind == NetworkActionKind.Send)
				{
					if (IsServer && !IsCurrentConnectionEpoch(action.TargetID, action.TargetConnectionEpoch))
						continue;
					try
					{
						Error err = peer.Send(action.TransferChannel, action.Data!, (int)action.TransferMode);
						if (err != Error.Ok)
						{
							GD.PushError("Send error: ", err);
							DisconnectEnetPeerAfterSendError(action.TargetID, peer, err);
						}
					}
					catch (Exception ex)
					{
						GD.PushError("Send failed for peer ", action.TargetID, ": ", ex);
						DisconnectEnetPeerAfterSendError(action.TargetID, peer, Error.Failed);
					}
				}
				else if (action.Force)
				{
					peer.PeerDisconnectNow();
					HandlePeerDisconnected(action.TargetID, peer);
				}
				else
				{
					peer.PeerDisconnect();
				}
			}
			catch (Exception ex)
			{
				GD.PushError("Error processing queued action: ", ex);
			}
		}
		if (_transport == NetworkTransport.WebSocket && _webSocketBackpressuredPeers.Count > 0 && dequeued == 0)
			Thread.Sleep(PollIntervalMs);
	}

	internal static bool ShouldDisconnectEnetPeerAfterSendError(Error error) => error != Error.Ok;

	private void DisconnectEnetPeerAfterSendError(int peerID, ENetPacketPeer peer, Error error)
	{
		if (!ShouldDisconnectEnetPeerAfterSendError(error)) return;
		try
		{
			// ENet rejected the packet. Continuing would leave the peer with a
			// silently incomplete reliable stream; retire it so it can reconnect
			// and receive a fresh authoritative snapshot.
			try { peer.PeerDisconnectNow(); }
			finally { HandlePeerDisconnected(peerID, peer); }
		}
		catch (Exception ex)
		{
			GD.PushError("Failed disconnecting peer after ENet send error: ", ex);
		}
	}

	private void RotateWebSocketAction(int peerID)
	{
		// Keep this peer's sends and disconnect in FIFO order as one group.
		// An ordered close for this socket must not block other sockets.
		_actionQueue.RotateMatchingBeforeBarrier(
			action => action.TargetID == peerID && (action.Kind is NetworkActionKind.Send or NetworkActionKind.Disconnect),
			action => action.Kind == NetworkActionKind.Broadcast
					&& action.ExceptPeer != peerID
					&& (action.ExceptPeers is null || Array.IndexOf(action.ExceptPeers, peerID) < 0));
	}

	private void ProcessOutboundOverflows()
	{
		foreach (int peerID in _overflowedPeerIds.Keys)
		{
			if (!_overflowedPeerIds.TryRemove(peerID, out long connectionEpoch)) continue;
			if (IsServer && !IsCurrentConnectionEpoch(peerID, connectionEpoch)) continue;
			PT.PrintWarn($"Disconnecting peer {peerID} after an outbound limit or protocol rejection.");
			if (_transport == NetworkTransport.WebSocket)
			{
				ProcessWebSocketAction(PendingNetworkAction.Disconnect(peerID, force: true, targetConnectionEpoch: connectionEpoch));
			}
			else if (IdToPeer.TryGetValue(peerID, out ENetPacketPeer? peer))
			{
				try
				{
					peer.PeerDisconnectNow();
					HandlePeerDisconnected(peerID, peer);
				}
				catch (Exception ex) { GD.PushError("Failed disconnecting overloaded ENet peer: ", ex); }
			}
		}
	}

	private void HandlePeerDisconnected(int peerID, ENetPacketPeer peer)
	{
		// A forced disconnect may also produce a later ENet disconnect event.
		// Retire the registered peer exactly once so occupancy cannot be stale.
		if (!PeerToId.TryRemove(peer, out int registeredPeerID)) return;
		if (registeredPeerID != peerID) peerID = registeredPeerID;
		long connectionEpoch = _peerMessageContexts.TryRemove(peerID, out NetworkMessageContext context)
			? context.ConnectionEpoch : 0;
		IdToPeer.TryRemove(peerID, out _);
		_overloadedPeerIDs.TryRemove(peerID, out _);
		EnqueueEvent(IsServer
			? DeferredNetworkEvent.PeerDisconnected(peerID, connectionEpoch)
			: DeferredNetworkEvent.ClientDisconnected());
	}

	private bool IsHannabonWebSocketBackpressured(PendingNetworkAction action)
	{
		if (action.Kind != NetworkActionKind.Send || !IsHannabonBrowserRuntimePeer(action.TargetID)
			|| _webSocketPeer is null || !_webSocketPeerIds.ContainsKey(action.TargetID)) return false;
		WebSocketPeer? socket = _webSocketPeer.GetPeer(action.TargetID);
		return socket != null && socket.GetCurrentOutboundBufferedAmount() + (action.Data?.Length ?? 0)
			> HannabonWebSocketHighWaterBytes;
	}

	private void EnqueueEvent(DeferredNetworkEvent e)
	{
		if (_shutdownd) return;
		bool message = e.Kind == DeferredNetworkEventKind.MessageReceived;
		if (message && IsServer)
		{
			// Capture role and epoch while the transport still owns this packet.
			// Live peer identities can disappear before the main-thread drain.
			if (!_peerMessageContexts.TryGetValue(e.PeerID, out var context)) return;
			// Use transport receipt time, not a later main-thread dispatch time:
			// world loading can delay the drain while this network task keeps polling.
			e = e with { MessageContext = context with { ReceivedAtMsec = Time.GetTicksMsec(), ReceivedAtStopwatchTicks = Stopwatch.GetTimestamp() } };
		}
		if (message && _overloadedPeerIDs.ContainsKey(e.PeerID)) return;
		if (!_mainThreadEventQueue.TryEnqueue(e, e.Data?.LongLength ?? 0, control: !message))
		{
			// Reliable messages must not be silently dropped while the room carries
			// on with partial state. Retire the offending connection exactly once.
			int overloadedPeerID = ResolveOverloadedPeerID(IsServer, e.PeerID);
			if (overloadedPeerID > 0 && _overloadedPeerIDs.TryAdd(overloadedPeerID, 0))
			{
				DisconnectPeer(overloadedPeerID, force: true);
				if (!IsServer) EnqueueEvent(DeferredNetworkEvent.ClientError(NetInstanceErrorEnum.InboundQueueOverflow));
			}
			return;
		}
		if (Interlocked.CompareExchange(ref _mainThreadDrainScheduled, 1, 0) == 0)
		{
			Callable.From(DrainEvents).CallDeferred();
		}
	}

	internal static int ResolveOverloadedPeerID(bool isServer, int eventPeerID) => isServer ? eventPeerID : 1;

	private void DrainEvents()
	{
		int processed = 0;
		try
		{
			if (_shutdownd)
			{
				ClearMainThreadEventQueue();
				return;
			}

			while (processed < MaxMainThreadEventsPerDrain && _mainThreadEventQueue.TryDequeue(out DeferredNetworkEvent e))
			{
				processed++;
				switch (e)
				{
					case { Kind: DeferredNetworkEventKind.PeerConnected }:
						string dataToken = Guid.NewGuid().ToString() + Guid.NewGuid().ToString();
						_dataServerTokens[e.PeerID] = dataToken;
						if (IsServer && !IsCurrentConnectionEpoch(e.PeerID, e.ConnectionEpoch)) break;
						PeerConnectedWithEpoch?.Invoke(e.PeerID, e.ConnectionEpoch);
						PeerConnected?.Invoke(e.PeerID);
						break;
					case { Kind: DeferredNetworkEventKind.PeerDisconnected }:
						_dataServerTokens.Remove(e.PeerID);
						PeerDisconnectedWithEpoch?.Invoke(e.PeerID, e.ConnectionEpoch);
						PeerDisconnected?.Invoke(e.PeerID);
						break;
					case { Kind: DeferredNetworkEventKind.ClientConnected }:
						ClientConnected?.Invoke();
						break;
					case { Kind: DeferredNetworkEventKind.ClientDisconnected }:
						ClientDisconnected?.Invoke();
						break;
					case { Kind: DeferredNetworkEventKind.ClientError }:
						ClientError?.Invoke(e.Error);
						break;
					case { Kind: DeferredNetworkEventKind.MessageReceived }:
						if (IsServer && !IsCurrentMessageConnection(e.PeerID, e.MessageContext)) break;
						MessageReceivedWithContext?.Invoke(e.PeerID, e.Data!, e.TransferMode, e.MessageContext);
						MessageReceived?.Invoke(e.PeerID, e.Data!, e.TransferMode);
						break;
				}
			}
		}
		finally
		{
			if (_shutdownd)
			{
				ClearMainThreadEventQueue();
				Interlocked.Exchange(ref _mainThreadDrainScheduled, 0);
			}
			else if (!_mainThreadEventQueue.IsEmpty)
			{
				// Keep the scheduled flag set while waiting, so the worker cannot
				// enqueue duplicate drains. Preserve FIFO events but give rendering
				// and input one frame before dispatching the next batch.
				ResumeDrainNextFrame();
			}
			else
			{
				Interlocked.Exchange(ref _mainThreadDrainScheduled, 0);
				// Close the enqueue/reset race: if an event arrived after the empty
				// check but before the reset, this drain must claim it again.
				if (!_shutdownd && !_mainThreadEventQueue.IsEmpty && Interlocked.CompareExchange(ref _mainThreadDrainScheduled, 1, 0) == 0)
					Callable.From(DrainEvents).CallDeferred();
			}
		}
	}

	private async void ResumeDrainNextFrame()
	{
		try
		{
			await Globals.Singleton.WaitFrame();
		}
		catch (Exception ex)
		{
			Interlocked.Exchange(ref _mainThreadDrainScheduled, 0);
			if (!_shutdownd) GD.PushError("Failed waiting to resume network event drain: ", ex);
			return;
		}

		if (_shutdownd)
		{
			ClearMainThreadEventQueue();
			Interlocked.Exchange(ref _mainThreadDrainScheduled, 0);
			return;
		}

		Callable.From(DrainEvents).CallDeferred();
	}

	private void ClearMainThreadEventQueue()
	{
		_mainThreadEventQueue.Clear();
	}

	public bool IsPeerConnected(int peerID)
	{
		return _transport == NetworkTransport.WebSocket ? _webSocketPeerIds.ContainsKey(peerID) : IdToPeer.ContainsKey(peerID);
	}

	public bool TryGetPeerIdentity(int peerID, out NetworkPeerIdentity identity) => _peerIdentities.TryGetValue(peerID, out identity);

	private void RegisterMessageConnection(int peerID, bool browserRuntime) =>
		_peerMessageContexts[peerID] = new(Interlocked.Increment(ref _nextMessageConnectionEpoch), browserRuntime);

	internal bool IsCurrentMessageConnection(int peerID, NetworkMessageContext context) =>
		IsCurrentConnectionEpoch(peerID, context.ConnectionEpoch);

	private const string HannabonWebSocketProtocol = "hannabon-roblox-compat.v1";

	private void OnWebSocketServerPeerConnected(long peerID)
	{
		int id = checked((int)peerID);
		_webSocketPeerIds[id] = 0;
		try
		{
			if (_webSocketPeer is { } peer && GodotObject.IsInstanceValid(peer))
				_webSocketServerSockets[id] = peer.GetPeer(id);
		}
		catch (Exception ex) { GD.PushWarning("Could not retain WebSocket peer for close diagnostics: ", ex.Message); }
		CapturePeerIdentity(id);
		RegisterMessageConnection(id, IsHannabonBrowserRuntimePeer(id));
		EnqueueEvent(DeferredNetworkEvent.PeerConnected(id, GetConnectionEpoch(id)));
	}

	private void OnWebSocketServerPeerDisconnected(long peerID)
	{
		int id = checked((int)peerID);
		if (!_webSocketPeerIds.TryRemove(id, out _)) return;
		long connectionEpoch = _peerMessageContexts.TryRemove(id, out NetworkMessageContext context)
			? context.ConnectionEpoch : 0;
		if (_webSocketServerSockets.TryRemove(id, out WebSocketPeer? socket)
			&& GodotObject.IsInstanceValid(socket))
		{
			try
			{
				string reason = socket.GetCloseReason() ?? "";
				if (reason.Length > 256) reason = reason[..256];
				PT.Print($"WebSocket peer closed id={id} code={socket.GetCloseCode()} reason={reason.Replace('\r', ' ').Replace('\n', ' ')} actionQueue={_actionQueue.Count}/{_actionQueue.Bytes}B eventQueue={_mainThreadEventQueue.Count}/{_mainThreadEventQueue.Bytes}B");
			}
			catch (Exception ex) { PT.PrintWarn($"WebSocket peer close details unavailable id={id}: {ex.GetType().Name}"); }
		}
		_peerIdentities.TryRemove(id, out _);
		_overloadedPeerIDs.TryRemove(id, out _);
		EnqueueEvent(DeferredNetworkEvent.PeerDisconnected(id, connectionEpoch));
	}

	private void ProcessWebSocketNetwork()
	{
		WebSocketMultiplayerPeer peer = _webSocketPeer ?? throw new NetworkException("WebSocket peer is not initialized");
		peer.Poll();

		if (!IsServer)
		{
			MultiplayerPeer.ConnectionStatus status = peer.GetConnectionStatus();
			if (status == MultiplayerPeer.ConnectionStatus.Connected && !_webSocketClientConnected)
			{
				_webSocketClientConnected = true;
				_webSocketClientSocket = peer.GetPeer(1);
				_webSocketClientSocket.HeartbeatInterval = 15;
				_webSocketPeerIds[1] = 0;
				EnqueueEvent(DeferredNetworkEvent.ClientConnected());
			}
			else if (status == MultiplayerPeer.ConnectionStatus.Disconnected && !_webSocketClientClosed)
			{
				_webSocketClientClosed = true;
				if (_webSocketClientSocket is { } socket)
					PT.Print($"WebSocket closed (code {socket.GetCloseCode()}): {socket.GetCloseReason()}");
				_webSocketClientSocket = null;
				EnqueueEvent(_webSocketClientConnected
					? DeferredNetworkEvent.ClientDisconnected()
					: DeferredNetworkEvent.ClientError(NetInstanceErrorEnum.DataChannelConnectFailure));
				_webSocketClientConnected = false;
				_webSocketPeerIds.Clear();
			}
		}

		// Poll above must still service control frames and outgoing buffers. Only
		// pause payload consumption; Godot retains it in its bounded receive buffer.
		if (_mainThreadEventQueue.Count >= WebSocketInboundHighWaterEvents) return;
		int packetsThisPoll = 0;
		while (peer.GetAvailablePacketCount() > 0 && packetsThisPoll < MaxInboundPacketsPerPoll)
		{
			int fromPeer = peer.GetPacketPeer();
			byte[] data = peer.GetPacket();
			TransferMode mode = peer.GetPacketMode() switch
			{
				MultiplayerPeer.TransferModeEnum.Reliable => TransferMode.Reliable,
				MultiplayerPeer.TransferModeEnum.UnreliableOrdered => TransferMode.UnreliableOrdered,
				_ => TransferMode.Unreliable
			};
			Interlocked.Exchange(ref _lastMessageTimestamp, Stopwatch.GetTimestamp());
			EnqueueEvent(DeferredNetworkEvent.MessageReceived(fromPeer, data, mode));
			packetsThisPoll++;
		}
	}

	private bool ProcessWebSocketAction(PendingNetworkAction action)
	{
		WebSocketMultiplayerPeer peer = _webSocketPeer ?? throw new NetworkException("WebSocket peer is not initialized");
		if (IsServer && (action.Kind is NetworkActionKind.Send or NetworkActionKind.Disconnect)
			&& !IsCurrentConnectionEpoch(action.TargetID, action.TargetConnectionEpoch)) return true;
		if (action.Kind == NetworkActionKind.Disconnect)
		{
			if (IsServer)
			{
				// Disconnect actions are queued. The peer can disappear before this
				// action drains; that is NOT a request to close the whole server host.
				if (_webSocketPeerIds.ContainsKey(action.TargetID))
				{
					peer.DisconnectPeer(action.TargetID, action.Force);
					if (action.Force) OnWebSocketServerPeerDisconnected(action.TargetID);
				}
			}
			else peer.Close();
			return true;
		}
		IEnumerable<int> targets = action.Kind == NetworkActionKind.Send
			? [action.TargetID]
			: _webSocketPeerIds.Keys;
		foreach (int target in targets)
		{
			bool excluded = target == action.ExceptPeer || action.ExceptPeers is not null && Array.IndexOf(action.ExceptPeers, target) >= 0;
			if (excluded || !_webSocketPeerIds.ContainsKey(target)) continue;
			// WebSocket clients marked as the trusted browser runtime speak only
			// JSON controls and the negotiated HBN3 state codec. Close the peer on
			// HBN1 or unknown binary payloads instead of silently dropping them.
			if (IsServer && IsHannabonBrowserRuntimePeer(target) && !IsHannabonBrowserPayload(action.Data))
			{
				GD.PushError("Rejected unsupported outbound browser codec frame for peer ", target);
				// Defer teardown until the current broadcast target enumeration ends.
				MarkOutboundOverflow(target, action.TargetConnectionEpoch != 0
					? action.TargetConnectionEpoch : CaptureTargetConnectionEpoch(target));
				continue;
			}
			peer.SetTargetPeer(target);
			peer.TransferChannel = action.TransferChannel;
			peer.TransferMode = action.TransferMode switch
			{
				TransferMode.Reliable => MultiplayerPeer.TransferModeEnum.Reliable,
				TransferMode.UnreliableOrdered => MultiplayerPeer.TransferModeEnum.UnreliableOrdered,
				_ => MultiplayerPeer.TransferModeEnum.Unreliable
			};
			Error error = peer.PutPacket(action.Data!);
			if (ShouldRetryWebSocketSend(action.Kind == NetworkActionKind.Send, error)) return false;
			if (error != Error.Ok)
			{
				GD.PushError("WebSocket send error: ", error);
				if (IsHannabonBrowserRuntimePeer(target))
					MarkOutboundOverflow(target, action.TargetConnectionEpoch != 0
						? action.TargetConnectionEpoch : CaptureTargetConnectionEpoch(target));
				else DisconnectWebSocketPeerAfterSendFailure(target);
			}
		}
		return true;
	}

	internal static bool ShouldRetryWebSocketSend(bool isSend, Error error) =>
		isSend && (error is Error.Busy or Error.OutOfMemory);

	private void DisconnectWebSocketPeerAfterSendFailure(int peerID)
	{
		WebSocketMultiplayerPeer? peer = _webSocketPeer;
		if (IsServer)
		{
			if (peer is not null && _webSocketPeerIds.ContainsKey(peerID))
			{
				peer.DisconnectPeer(peerID, true);
				OnWebSocketServerPeerDisconnected(peerID);
			}
			return;
		}

		if (peer is null || _webSocketClientClosed) return;
		peer.Close();
		_webSocketClientClosed = true;
		_webSocketClientSocket = null;
		_webSocketPeerIds.Clear();
		EnqueueEvent(_webSocketClientConnected
			? DeferredNetworkEvent.ClientDisconnected()
			: DeferredNetworkEvent.ClientError(NetInstanceErrorEnum.NetworkError));
		_webSocketClientConnected = false;
	}

	private bool IsHannabonBrowserRuntimePeer(int peerID) =>
		_peerIdentities.TryGetValue(peerID, out NetworkPeerIdentity identity)
		&& string.Equals(identity.ClientRuntime, "zoetrope-moonsharp-v1", StringComparison.Ordinal);

	private static bool IsHannabonBrowserPayload(byte[]? data) => data is { Length: > 0 }
		&& (data[0] == (byte)'{' || HannabonStateBinary.IsBinary(data));

	private void CapturePeerIdentity(int peerID)
	{
		try
		{
			string requestedUrl = _webSocketPeer?.GetPeer(peerID).GetRequestedUrl() ?? "";
			int queryIndex = requestedUrl.IndexOf('?');
			if (queryIndex < 0) return;
			foreach (string pair in requestedUrl[(queryIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
			{
				string[] entry = pair.Split('=', 2);
				if (entry.Length != 2 || entry[0] != "identity") continue;
				string encoded = Uri.UnescapeDataString(entry[1]).Replace('-', '+').Replace('_', '/');
				encoded = encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=');
				using JsonDocument document = JsonDocument.Parse(Convert.FromBase64String(encoded));
				JsonElement value = document.RootElement;
				NetworkPeerIdentity identity = new(
					value.GetProperty("PlayerID").GetInt32(),
					value.GetProperty("Name").GetString() ?? "",
					value.GetProperty("IsStaff").GetBoolean(),
					value.GetProperty("CanChat").GetBoolean(),
					value.GetProperty("IsAgeRestricted").GetBoolean(),
					value.GetProperty("AccountID").GetString() ?? "",
					value.GetProperty("AppearanceJson").GetString() ?? "{}",
					value.GetProperty("ClientRuntime").GetString() ?? "",
					value.GetProperty("Release").GetString() ?? "",
					value.GetProperty("WorldSha256").GetString() ?? "");
				if (identity.PlayerID > 0 && !string.IsNullOrWhiteSpace(identity.Name)) _peerIdentities[peerID] = identity;
				return;
			}
		}
		catch (Exception ex)
		{
			PT.PrintWarn("Rejected invalid trusted WebSocket identity: ", ex.Message);
		}
	}

	public delegate void MessageReceivedHandler(int peerID, byte[] data, TransferMode transferMode);
	public delegate void ContextMessageReceivedHandler(int peerID, byte[] data, TransferMode transferMode, NetworkMessageContext context);

	public enum NetInstanceErrorEnum
	{
		DataChannelConnectFailure,
		DataChannelAuthFailure,
		NetworkError,
		InboundQueueOverflow
	}

	private enum NetworkActionKind : byte
	{
		Send,
		Broadcast,
		Disconnect
	}

	private readonly struct PendingNetworkAction
	{
		public NetworkActionKind Kind { get; init; }
		public int TargetID { get; init; }
		public long TargetConnectionEpoch { get; init; }
		public byte[]? Data { get; init; }
		public TransferMode TransferMode { get; init; }
		public int TransferChannel { get; init; }
		public int ExceptPeer { get; init; }
		public int[]? ExceptPeers { get; init; }
		public bool Force { get; init; }

		public static PendingNetworkAction Send(int targetID, byte[] data, TransferMode mode, int channel, long targetConnectionEpoch = 0) => new()
		{
			Kind = NetworkActionKind.Send,
			TargetID = targetID,
			TargetConnectionEpoch = targetConnectionEpoch,
			Data = data,
			TransferMode = mode,
			TransferChannel = channel,
			ExceptPeer = -1
		};

		public static PendingNetworkAction Broadcast(byte[] data, TransferMode mode, int channel, int[]? exceptPeers) => new()
		{
			Kind = NetworkActionKind.Broadcast,
			Data = data,
			TransferMode = mode,
			TransferChannel = channel,
			ExceptPeer = -1,
			ExceptPeers = exceptPeers
		};

		public static PendingNetworkAction BroadcastExcept(byte[] data, TransferMode mode, int channel, int exceptPeer) => new()
		{
			Kind = NetworkActionKind.Broadcast,
			Data = data,
			TransferMode = mode,
			TransferChannel = channel,
			ExceptPeer = exceptPeer
		};

		public static PendingNetworkAction Disconnect(int targetID, bool force, long targetConnectionEpoch = 0) => new()
		{
			Kind = NetworkActionKind.Disconnect,
			TargetID = targetID,
			TargetConnectionEpoch = targetConnectionEpoch,
			ExceptPeer = -1,
			Force = force
		};
	}

	private enum DeferredNetworkEventKind : byte
	{
		PeerConnected,
		PeerDisconnected,
		ClientConnected,
		ClientDisconnected,
		ClientError,
		MessageReceived
	}

	private readonly struct DeferredNetworkEvent
	{
		public DeferredNetworkEventKind Kind { get; init; }
		public int PeerID { get; init; }
		public long ConnectionEpoch { get; init; }
		public byte[]? Data { get; init; }
		public TransferMode TransferMode { get; init; }
		public NetInstanceErrorEnum Error { get; init; }
		public NetworkMessageContext MessageContext { get; init; }

		public static DeferredNetworkEvent PeerConnected(int peerID, long connectionEpoch) => new()
			{ Kind = DeferredNetworkEventKind.PeerConnected, PeerID = peerID, ConnectionEpoch = connectionEpoch };
		public static DeferredNetworkEvent PeerDisconnected(int peerID, long connectionEpoch) => new()
			{ Kind = DeferredNetworkEventKind.PeerDisconnected, PeerID = peerID, ConnectionEpoch = connectionEpoch };
		public static DeferredNetworkEvent ClientConnected() => new() { Kind = DeferredNetworkEventKind.ClientConnected };
		public static DeferredNetworkEvent ClientDisconnected() => new() { Kind = DeferredNetworkEventKind.ClientDisconnected };
		public static DeferredNetworkEvent ClientError(NetInstanceErrorEnum error) => new() { Kind = DeferredNetworkEventKind.ClientError, Error = error };
		public static DeferredNetworkEvent MessageReceived(int peerID, byte[] data, TransferMode mode) => new()
		{
			Kind = DeferredNetworkEventKind.MessageReceived,
			PeerID = peerID,
			Data = data,
			TransferMode = mode
		};
	}
}

public readonly record struct NetworkMessageContext(long ConnectionEpoch, bool IsBrowserRuntime, ulong ReceivedAtMsec = 0, long ReceivedAtStopwatchTicks = 0);

public readonly record struct NetworkPeerIdentity(
	int PlayerID,
	string Name,
	bool IsStaff,
	bool CanChat,
	bool IsAgeRestricted,
	string AccountID,
	string AppearanceJson,
	string ClientRuntime,
	string Release,
	string WorldSha256);

public enum NetworkTransport
{
	Enet,
	WebSocket
}

public enum AuthorityMode
{
	Server,
	Authority,
	Any
}

internal static class NetworkSilenceTimeout
{
	internal static bool HasElapsed(long startTimestamp, long currentTimestamp, double timeoutSeconds)
		=> Stopwatch.GetElapsedTime(startTimestamp, currentTimestamp).TotalSeconds > timeoutSeconds;
}

public enum TransferMode
{
	Reliable = (int)ENetPacketPeer.FlagReliable,
	UnreliableOrdered = (int)ENetPacketPeer.FlagUnreliableFragment,
	Unreliable = (int)ENetPacketPeer.FlagUnsequenced,
}

public class NetworkException(string err) : Exception(err) { }
