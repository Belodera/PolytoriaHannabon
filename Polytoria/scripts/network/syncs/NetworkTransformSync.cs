// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using MemoryPack;
using Polytoria.Attributes;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Services;
using Polytoria.Networking;
using Polytoria.Shared;
using Polytoria.Utils;
using Polytoria.Utils.Compression;
using Polytoria.Utils.DTOs;
using System.Collections.Generic;
using System.Linq;
using static Polytoria.Datamodel.Services.NetworkService;

namespace Polytoria.Client.Networking;

[Internal, NoSync]
public partial class NetworkTransformSync : Instance
{
	private const int MaxRememberedRemovedNetworkIDs = 65536;
	private const int MaxTransformBatchEntries = 64;
	private const int MaxTransformBatchPacketBytes = 1024;
	private const int MaxInitialTransformEntriesPerPacket = 128;

	internal NetworkService NetService = null!;
	private readonly Dictionary<string, PendingTransform> _pendingTransforms = [];
	private readonly HashSet<string> _removedNetworkIDs = [];
	private readonly Queue<string> _removedNetworkIDOrder = [];

	// Pending Transform batch update
	private readonly Dictionary<string, PendingBatchTransform> _pendingBatchUpdate = [];
	private double _batchTimer = 0.0;

	private static readonly bool _useNetworkLog = false;

	static NetworkTransformSync()
	{
		if (Globals.IsInGDEditor) return;
		_useNetworkLog = OS.HasFeature("netlog");
	}

	public override void Init()
	{
		SetProcess(true);
		SetPhysicsProcess(true);
		base.Init();
	}

	public override void PhysicsProcess(double delta)
	{
		base.PhysicsProcess(delta);
		// Sample server-owned poses at the native 60 Hz transport cadence;
		// physics still runs at its configured rate. Property ticks use the
		// same limiter rather than adding a second phase of duplicate samples.
		if (NetService.IsServer) NetService.FlushHannabonBrowserState(periodic: true);
	}

	public override void Process(double delta)
	{
		base.Process(delta);
		if (NetService.IsServer)
		{
			if (TransformBatchCadence.Advance(ref _batchTimer, delta))
			{
				if (_pendingBatchUpdate.Count > 0)
					BroadcastBatchedTransforms();
				_pendingBatchUpdate.Clear();
			}
			// A stream cursor can become ready after the physics flush, or on a
			// process frame without a physics tick. Service it here as well; the
			// network service accounts both call sites against one frame budget.
			NetService.AdvanceStreaming();
		}
	}


	public void SyncAllTransformToPeer(int peerID)
	{
		NetworkedObject[] allNetObjs = NetService.GetNativeReplicationSet(peerID);
		NetBatchTransformData[] transforms = PackTransforms(allNetObjs);
		if (transforms.Length == 0)
		{
			RpcId(peerID, nameof(NetRecvChunk), ZstdCompressionUtils.Compress(SerializeUtils.Serialize(transforms)), true);
			return;
		}

		for (int offset = 0; offset < transforms.Length; offset += MaxInitialTransformEntriesPerPacket)
		{
			int count = System.Math.Min(MaxInitialTransformEntriesPerPacket, transforms.Length - offset);
			NetBatchTransformData[] chunk = new NetBatchTransformData[count];
			System.Array.Copy(transforms, offset, chunk, 0, count);
			byte[] rawData = ZstdCompressionUtils.Compress(SerializeUtils.Serialize(chunk));
			bool isLastChunk = offset + chunk.Length >= transforms.Length;
			RpcId(peerID, nameof(NetRecvChunk), rawData, isLastChunk);
		}
	}

	public void SendChunk(NetworkedObject[] netObjs, Player plr)
	{
		byte[] rawData = ZstdCompressionUtils.Compress(SerializeUtils.Serialize(PackTransforms(netObjs)));
		RpcId(plr.PeerID, nameof(NetRecvChunk), rawData, false);
	}

	public void BroadcastChunk(NetworkedObject[] netObjs)
	{
		if (NetService.NetInstance is { } network)
		{
			if (NetService.HasNativeInstanceStreams)
			{
				byte[]? rawData = null;
				foreach (int peer in network.PeerIds)
					if (peer != NetService.LocalPeerID && !NetService.IsHannabonBrowserPeer(peer) && !NetService.HasNativeInstanceStream(peer))
						RpcId(peer, nameof(NetRecvChunk), rawData ??= EncodeTransformChunk(netObjs), false);
				return;
			}
			if (!network.HasNativeRpcBroadcastRecipients()) return;
		}
		Rpc(nameof(NetRecvChunk), EncodeTransformChunk(netObjs), false);
	}

	private static byte[] EncodeTransformChunk(NetworkedObject[] netObjs) =>
		ZstdCompressionUtils.Compress(SerializeUtils.Serialize(PackTransforms(netObjs)));

	private static NetBatchTransformData[] PackTransforms(NetworkedObject[] netObjs)
	{
		List<NetBatchTransformData> data = [];
		foreach (NetworkedObject item in netObjs)
		{
			if (item is Dynamic dyn && IsReplicableDynamic(dyn)
				&& (dyn is not Physical physical || !VehicleWeldAssembly.IsFollower(physical)))
			{
				data.Add(new()
				{
					NetID = dyn.NetworkedObjectID,
					Value = TransformPayloadDto.ToArray(dyn.GetLocalTransform())
				});
			}
		}
		return [.. data];
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRecvChunk(byte[] rawBytes, bool isFirstInit)
	{
		NetBatchTransformData[]? netObjsData;
		try
		{
			netObjsData = rawBytes is { Length: > 0 }
				? SerializeUtils.Deserialize<NetBatchTransformData[]>(ZstdCompressionUtils.Decompress(rawBytes))
				: [];
		}
		catch (System.Exception ex)
		{
			PT.PrintErr("Rejected malformed transform snapshot: ", ex);
			return;
		}
		if (netObjsData == null) return;
		if (!isFirstInit && NetService.ReplicateSync.TryApplyNativeInstancePoses(netObjsData)) return;

		foreach (NetBatchTransformData item in netObjsData)
		{
			if (string.IsNullOrEmpty(item.NetID) || !TransformAuthority.ValidPayload(item.Value)) continue;
			// There might be newer pending transforms
			if (_pendingTransforms.ContainsKey(item.NetID)) { continue; }
			RecvUpdateTransformHandler(item.NetID, TransformPayloadDto.FromArray(item.Value), 1, true, false);
		}

		if (isFirstInit)
		{
			NetService.NetTransformSyncd();
		}
	}

	internal void ApplyNativeAdmissionPose(Dynamic dyn, TransformPayloadDto pose)
	{
		// A staged atomic model is intentionally hidden. Its trusted initial pose
		// still belongs to that instance and must be applied before it is revealed.
		if (IsLiveDynamic(dyn) && CheckDynAuthor(dyn, 1)
			&& (dyn is not Physical physical || !VehicleWeldAssembly.IsFollower(physical)))
			dyn.UpdateTransformFromNet(dyn.TransformNetworkPass(1, pose), isReliable: true, lerpTransform: false);
	}

	public void SendUpdateTransform(Dynamic dyn, bool isReliable = false, int sendTo = 0, bool lerpTransform = false)
	{
		if (!IsReplicableDynamic(dyn)) return;
		if (dyn is Physical physical && VehicleWeldAssembly.IsFollower(physical)) return;
		// If not ready, return
		if (!dyn.IsNetworkReady) return;
		if (!dyn.Root.IsLoaded) return;

		// If is in creator, return
		if (NetService.NetworkMode == NetworkModeEnum.Creator) return;

		// Check if self has the network authority
		if (!CheckDynAuthor(dyn, NetService.LocalPeerID)) return;

		TransformPayloadDto payload = TransformPayloadDto.FromGDTransform(dyn.GetLocalTransform());
		string objID = dyn.NetworkedObjectID;
		string parentId = dyn.NetworkParent?.NetworkedObjectID ?? "";

		if (sendTo != 0)
		{
			if (NetService.IsServer && !NetService.NativeInstanceVisible(sendTo,objID,parentId)) return;
			if (isReliable)
			{
				RpcId(sendTo, nameof(NetRecvUpdateTransformReliable), objID, payload, lerpTransform);
			}
			else
			{
				RpcId(sendTo, nameof(NetRecvUpdateTransform), objID, payload, lerpTransform);
			}
		}
		else
		{
			if (NetService.HasNativeInstanceStreams && NetService.NetInstance is { } network)
			{
				string method=isReliable?nameof(NetRecvUpdateTransformReliable):nameof(NetRecvUpdateTransform);
				foreach (int peer in network.PeerIds)
					if (peer!=NetService.LocalPeerID&&!NetService.IsHannabonBrowserPeer(peer)&&NetService.NativeInstanceVisible(peer,objID,parentId))
						RpcId(peer,method,objID,payload,lerpTransform);
				return;
			}
			if (isReliable)
			{
				if (_useNetworkLog) { PT.Print($"[Net] [Transform] {dyn.NetworkPath} Reliable update"); }

				Rpc(nameof(NetRecvUpdateTransformReliable), objID, payload, lerpTransform);
			}
			else
			{
				Rpc(nameof(NetRecvUpdateTransform), objID, payload, lerpTransform);
			}
		}
	}


	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.UnreliableOrdered)]
	private void NetRecvUpdateTransform(string objID, TransformPayloadDto transform, bool lerpTransform)
	{
		RecvUpdateTransformHandler(objID, transform, RemoteSenderId, false, lerpTransform);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvUpdateTransformReliable(string objID, TransformPayloadDto transform, bool lerpTransform)
	{
		RecvUpdateTransformHandler(objID, transform, RemoteSenderId, true, lerpTransform);
	}

	private void RecvUpdateTransformHandler(string objID, TransformPayloadDto transform, int fromPeer, bool isReliable, bool lerpTransform)
	{
		if (string.IsNullOrEmpty(objID)) return;
		if (_removedNetworkIDs.Contains(objID)) return;
		if (transform == null || !TransformAuthority.ValidPayload(transform.Data)) return;
		if (NetService.Root.GetNetObjectFromID(objID) is Dynamic dyn)
		{
			if (!IsReplicableDynamic(dyn)) { _pendingTransforms.Remove(objID); return; }
			if (!CheckDynAuthor(dyn, fromPeer)) return;
			// A follower packet can already be in flight when its weld assembly is
			// formed. Applying it through Dynamic's pose adapter would move the
			// canonical root using a stale, independently simulated part pose.
			if (dyn is Physical physical && VehicleWeldAssembly.IsFollower(physical))
			{
				_pendingTransforms.Remove(objID);
				return;
			}
			dyn.UpdateTransformFromNet(dyn.TransformNetworkPass(fromPeer, transform), isReliable, lerpTransform);
		}
		else
		{
			// A remote sender cannot create authoritative server objects by naming
			// missing IDs. Client-side out-of-order replication remains supported,
			// with a finite backlog rather than an unbounded allocation sink.
			if (NetService.IsServer || (_pendingTransforms.Count >= 65536 && !_pendingTransforms.ContainsKey(objID))) return;
			if (NetService.NativeInstanceStreamingClient && NetService.IsPlaceReplicationDone) return;
			if (_useNetworkLog) { PT.Print($"[Net] [Transform] [?] {objID} Pending"); }
			_pendingTransforms[objID] = new() { Transform = transform, FromPeer = fromPeer };
		}
	}

	private static bool CheckDynAuthor(Dynamic dyn, int fromPeer)
	{
		// CheckAuthority grants every sender authority on a server process. That
		// shortcut is appropriate for local server writes, not remote transforms.
		return TransformAuthority.Allows(fromPeer, dyn.NetworkAuthority, dyn.NetTransformAuthority);
	}

	private static bool IsLiveDynamic(Dynamic dyn) => !dyn.IsDeleted
		&& GodotObject.IsInstanceValid(dyn.GDNode3D) && !dyn.GDNode3D.IsQueuedForDeletion();

	private static bool IsReplicableDynamic(Dynamic dyn) => TransformAuthority.IsReplicable(IsLiveDynamic(dyn), dyn.ShouldReplicate);

	internal void ApplyPendingTransforms(Dynamic dyn)
	{
		if (!IsReplicableDynamic(dyn)) return;
		string objID = dyn.NetworkedObjectID;

		if (_pendingTransforms.TryGetValue(objID, out var pending))
		{
			_pendingTransforms.Remove(objID);
			if (dyn is Physical physical && VehicleWeldAssembly.IsFollower(physical)) return;
			if (CheckDynAuthor(dyn, pending.FromPeer))
				dyn.UpdateTransformFromNet(dyn.TransformNetworkPass(pending.FromPeer, pending.Transform), true, false);
		}
	}

	internal void ForgetNetworkObject(string networkID)
	{
		if (_removedNetworkIDs.Add(networkID))
		{
			_removedNetworkIDOrder.Enqueue(networkID);
			while (_removedNetworkIDOrder.Count > MaxRememberedRemovedNetworkIDs)
				_removedNetworkIDs.Remove(_removedNetworkIDOrder.Dequeue());
		}
		_pendingTransforms.Remove(networkID);
		_pendingBatchUpdate.Remove(networkID);
	}

	internal void DropNativeStreamTransform(string id) => _pendingTransforms.Remove(id);

	public override void PreDelete()
	{
		SetProcess(false);
		_pendingTransforms.Clear();
		_removedNetworkIDs.Clear();
		_removedNetworkIDOrder.Clear();
		_pendingBatchUpdate.Clear();
		base.PreDelete();
	}

	public void SendTransformToServer(Dynamic dyn, TransformPayloadDto payload, bool lerpTransform = false)
	{
		if (!IsReplicableDynamic(dyn)) return;
		if (dyn is Physical physical && VehicleWeldAssembly.IsFollower(physical)) return;
		// Return if not ready
		if (!dyn.IsNetworkReady || !dyn.Root.IsLoaded) return;

		// Ignore in creator
		if (NetService.NetworkMode == NetworkModeEnum.Creator) return;

		// Check authority
		if (!CheckDynAuthor(dyn, NetService.LocalPeerID)) return;

		string objID = dyn.NetworkedObjectID;

		RpcId(1, nameof(NetRecvTransformOnServer), objID, payload, lerpTransform);
	}

	public void BroadcastTransformFromServer(Dynamic dyn, TransformPayloadDto payload, bool lerpTransform, int excludePeer = -1, bool reliable = true)
	{
		if (!IsReplicableDynamic(dyn)) return;
		if (!NetService.IsServer) return;
		// A script can explicitly publish a follower transform while the vehicle
		// is fused. Preserve reliable/explicit updates by publishing the current
		// canonical root pose instead of an independently moving chassis part.
		if (dyn is Physical physical && VehicleWeldAssembly.GetRoot(physical) is Physical root && root != physical)
		{
			dyn = root;
			payload = TransformPayloadDto.FromGDTransform(root.GetLocalTransform());
		}
		if (!IsReplicableDynamic(dyn) || !dyn.IsNetworkReady) return;
		string objID = dyn.NetworkedObjectID;

		SetPendingBatch(objID, new(payload, lerpTransform, excludePeer, dyn.NetworkParent?.NetworkedObjectID ?? "")
		{
			Reliable = reliable,
			Forced = true
		});
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.UnreliableOrdered, CallLocal = false)]
	private void NetRecvTransformOnServer(string objID, TransformPayloadDto transform, bool lerpTransform)
	{
		int fromPeer = RemoteSenderId;
		if (!NetService.TryConsumeReplicatedStateIngress(fromPeer, transform: true, out bool startDisconnect))
		{
			if (startDisconnect) NetService.DisconnectPeer(fromPeer, "Transform update rate limit exceeded.", DisconnectionCodeEnum.NetInstanceFailure);
			return;
		}
		if (string.IsNullOrEmpty(objID)) return;

		if (NetService.Root.GetNetObjectFromID(objID) is Dynamic dyn && IsReplicableDynamic(dyn))
		{
			if (!CheckDynAuthor(dyn, fromPeer))
			{
				PT.PrintErr($"[Net] Unauthorized transform from peer {fromPeer} for {objID}");
				return;
			}

			if (transform == null || !TransformAuthority.ValidPayload(transform.Data)) return;
			// Followers are frozen members of one rigid body. Their transform
			// packets cannot author the assembly pose and should not be relayed to
			// every other peer as if they were independent bodies.
			if (dyn is Physical physical && VehicleWeldAssembly.IsFollower(physical)) return;

			// server-side validation
			if (!dyn.TransformNetworkCheck(transform))
			{
				PT.PrintErr($"[Net] Invalid transform from peer {fromPeer}");

				// Send correction back
				SendUpdateTransform(dyn, true, fromPeer);
				return;
			}
			TransformPayloadDto processed = dyn.TransformNetworkPass(fromPeer, transform);

			// If is equal approx to last, return
			if (processed.IsEqualApprox(TransformPayloadDto.FromGDTransform(dyn.GetLocalTransform())))
				return;

			// Update on server
			dyn.UpdateTransformFromNet(processed, false, lerpTransform);

			// Add to batch pending
			SetPendingBatch(objID, new(processed, lerpTransform, fromPeer, dyn.NetworkParent?.NetworkedObjectID ?? ""));
		}
	}

	private void BroadcastGroupedBatch(List<BatchTransformData> batch, string rpcName, TransferMode transferMode, int excludePeer = -1)
	{
		if (NetService.NetInstance == null || batch.Count == 0) return;

		// Keep unreliable transform loss local to a bounded set of objects. A
		// world-wide packet can exceed the transport MTU by orders of magnitude;
		// one missing fragment would otherwise discard every transform in it.
		for (int start = 0; start < batch.Count; start += MaxTransformBatchEntries)
			BroadcastTransformBatchChunk(batch, start,
				System.Math.Min(MaxTransformBatchEntries, batch.Count - start), rpcName, transferMode, excludePeer);
	}

	private void BroadcastTransformBatchChunk(List<BatchTransformData> batch, int start, int count,
		string rpcName, TransferMode transferMode, int excludePeer)
	{
		NetworkInstance? netInstance = NetService.NetInstance;
		if (netInstance == null) return;
		BatchTransformData[] chunk = new BatchTransformData[count];
		batch.CopyTo(start, chunk, 0, count);
		byte[] packet = BuildRpcPacket(rpcName, SerializeUtils.Serialize<BatchTransformData[]>(chunk));
		if (packet.Length > MaxTransformBatchPacketBytes && count > 1)
		{
			int firstCount = count / 2;
			BroadcastTransformBatchChunk(batch, start, firstCount, rpcName, transferMode, excludePeer);
			BroadcastTransformBatchChunk(batch, start + firstCount, count - firstCount, rpcName, transferMode, excludePeer);
			return;
		}

		if (NetService.HasNativeInstanceStreams)
		{
			foreach (int peer in netInstance.PeerIds)
			{
				if (peer==excludePeer||peer==NetService.LocalPeerID||NetService.IsHannabonBrowserPeer(peer)) continue;
				if (!NetService.HasNativeInstanceStream(peer)
					|| chunk.All(item=>NetService.NativeInstanceVisible(peer,item.ObjID,item.ParentId)))
					netInstance.SendMessage(peer,packet,transferMode);
				else
				{
					var visible=chunk.Where(item=>NetService.NativeInstanceVisible(peer,item.ObjID,item.ParentId)).ToArray();
					if (visible.Length!=0)
						netInstance.SendMessage(peer,BuildRpcPacket(rpcName,SerializeUtils.Serialize(visible)),transferMode);
				}
			}
			return;
		}
		if (excludePeer == -1)
		{
			netInstance.BroadcastMessage(packet, transferMode);
		}
		else
		{
			netInstance.BroadcastMessageExcept(packet, transferMode, 0, excludePeer);
		}
	}

	private void BroadcastBatchedTransforms()
	{
		if (NetService.NetInstance is not { } network || _pendingBatchUpdate.Count == 0) return;
		bool hasNativeRecipients = NetService.HasNativeInstanceStreams
			? network.PeerIds.Any(peer => peer != NetService.LocalPeerID && !NetService.IsHannabonBrowserPeer(peer))
			: network.HasNativeRpcBroadcastRecipients();

		Dictionary<int, List<BatchTransformData>> reliableExcept = [];
		Dictionary<int, List<BatchTransformData>> unreliableExcept = [];

		List<BatchTransformData> reliableAll = [];
		List<BatchTransformData> unreliableAll = [];

		foreach (var (k, pending) in _pendingBatchUpdate)
		{
			if (NetService.Root.GetNetObjectFromID(k) is not Dynamic browserDynamic || !IsReplicableDynamic(browserDynamic)) continue;
			// Local coordinates sampled under the previous parent are invalid
			// after reparenting. The admission snapshot carries the new pose.
			if ((browserDynamic.NetworkParent?.NetworkedObjectID ?? "") != pending.ParentId) continue;
			// An update may have entered this batch just before a weld completed.
			// Recheck membership at flush time so a newly fused follower is never
			// sent as a second source of truth for the chassis.
			if (browserDynamic is Physical physical && VehicleWeldAssembly.IsFollower(physical)) continue;
			NetService.RecordHannabonBrowserTransform(browserDynamic, pending.Transform, pending.ExcludePeer);
			if (!hasNativeRecipients) continue;
			BatchTransformData batchData = new(
				k,
				pending.Transform.Data,
				pending.LerpTransform
			) { ParentId = pending.ParentId };

			if (pending.Reliable)
			{
				if (pending.ExcludePeer == -1)
				{
					reliableAll.Add(batchData);
				}
				else
				{
					GetOrCreateBatch(reliableExcept, pending.ExcludePeer).Add(batchData);
				}
			}
			else
			{
				if (pending.ExcludePeer == -1)
				{
					unreliableAll.Add(batchData);
				}
				else
				{
					GetOrCreateBatch(unreliableExcept, pending.ExcludePeer).Add(batchData);
				}
			}
		}

		BroadcastGroupedBatch(reliableAll, nameof(NetRecvBatchedTransformsReliable), TransferMode.Reliable);
		BroadcastGroupedBatch(unreliableAll, nameof(NetRecvBatchedTransformsUnreliable), TransferMode.UnreliableOrdered);

		// Send reliable batches
		foreach (var (peerID, batch) in reliableExcept)
		{
			BroadcastGroupedBatch(batch, nameof(NetRecvBatchedTransformsReliable), TransferMode.Reliable, peerID);
		}

		// Send unreliable batches
		foreach (var (peerID, batch) in unreliableExcept)
		{
			BroadcastGroupedBatch(batch, nameof(NetRecvBatchedTransformsUnreliable), TransferMode.UnreliableOrdered, peerID);
		}
	}

	private void SetPendingBatch(string objID, PendingBatchTransform entry)
	{
		if (_pendingBatchUpdate.TryGetValue(objID, out var existing) && existing.ParentId == entry.ParentId)
		{
			if (!entry.Forced && (existing.Forced || existing.Transform?.IsEqualApprox(entry.Transform) == true))
				return;

			// A physics sample can follow a reliable pose in the same send window.
			// Send the latest pose while retaining the pending delivery and snap.
			if (existing.Reliable && !entry.Reliable && existing.ExcludePeer == entry.ExcludePeer)
			{
				entry.Reliable = true;
				entry.LerpTransform &= existing.LerpTransform;
			}
		}

		_pendingBatchUpdate[objID] = entry;
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvBatchedTransformsReliable(byte[] transformsRaw)
	{
		RecvBatchedTransforms(transformsRaw, true);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.UnreliableOrdered)]
	private void NetRecvBatchedTransformsUnreliable(byte[] transformsRaw)
	{
		RecvBatchedTransforms(transformsRaw, false);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.UnreliableOrdered)]
	private void RecvBatchedTransforms(byte[] transformsRaw, bool isReliable)
	{
		BatchTransformData[]? transforms;
		try
		{
			transforms = transformsRaw is { Length: > 0 }
				? SerializeUtils.Deserialize<BatchTransformData[]>(transformsRaw)
				: [];
		}
		catch (System.Exception ex)
		{
			PT.PrintErr("Rejected malformed transform batch: ", ex);
			return;
		}
		if (transforms == null) return;
		foreach (var data in transforms)
		{
			if (string.IsNullOrEmpty(data.ObjID) || !TransformAuthority.ValidPayload(data.Transform)) continue;
			// A batch is only a transport optimization: ownership, compatibility
			// filtering and out-of-order objects must follow the single-item path.
			RecvUpdateTransformHandler(data.ObjID, TransformPayloadDto.FromArray(data.Transform), RemoteSenderId, isReliable, data.Lerp);
		}
	}

	private static List<BatchTransformData> GetOrCreateBatch(Dictionary<int, List<BatchTransformData>> dict, int excludePeer)
	{
		if (!dict.TryGetValue(excludePeer, out var list))
		{
			list = [];
			dict[excludePeer] = list;
		}

		return list;
	}

	private struct PendingBatchTransform(TransformPayloadDto transform, bool lerpTransform, int excludePeer, string parentId)
	{
		public TransformPayloadDto Transform = transform;
		public bool LerpTransform = lerpTransform;
		public int ExcludePeer = excludePeer;
		public string ParentId = parentId;
		public bool Reliable = false;
		public bool Forced = false;
	}

	private struct PendingTransform()
	{
		public TransformPayloadDto Transform = default!;
		public int FromPeer;
		public int ToPeer = -1;
	}

	[MemoryPackable]
	public partial struct BatchTransformData
	{
		public string ObjID = null!;
		public byte[] Transform = null!;
		public bool Lerp = false;
		[MemoryPackIgnore] internal string? ParentId;

		public BatchTransformData(string objID, byte[] transform, bool lerp)
		{
			ObjID = objID;
			Transform = transform;
			Lerp = lerp;
		}
	}
}

internal static class TransformBatchCadence
{
	private const double Interval = 1.0 / 60.0;
	internal static bool Advance(ref double elapsed, double delta)
	{
		elapsed += delta;
		if (elapsed + 1e-9 < Interval) return false;
		// Retain the fractional interval so irregular frames do not accumulate
		// cadence drift. Send only the newest batch after a stall.
		elapsed = System.Math.Max(0, elapsed % Interval);
		if (elapsed < 1e-9 || Interval - elapsed < 1e-9) elapsed = 0;
		return true;
	}
}
