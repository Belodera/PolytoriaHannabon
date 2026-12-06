// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Client.Networking;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Services;
using Polytoria.Shared;
using Polytoria.Utils;
using Polytoria.Utils.Compression;
using Polytoria.Utils.DTOs;
using System;
using System.Collections.Generic;
using System.Linq;
using static Polytoria.Datamodel.Services.NetworkService;

namespace Polytoria.Networking.Synchronizers;

[Internal, NoSync]
public sealed partial class NetworkReplicateSync : Instance
{
	private const int PlaceReplicationChunkSize = 300;
	private const int MaxPendingParentLookupsPerFrame = 64;
	private const int MaxPendingReplicateParents = 16384;
	private const int MaxPendingReplicateObjects = 65536;
	internal NetworkService NetService = null!;

	// Queue for pending replicate data (waiting for node to spawn)
	private readonly Dictionary<string, List<NetReplicateData>> _pendingReplicates = [];
	private readonly Dictionary<string, Dictionary<string, int>> _pendingReplicateIndicesByParent = [];
	private readonly List<string> _pendingReplicateScanOrder = [];
	private readonly Dictionary<string, int> _pendingReplicateScanIndices = [];
	private readonly HashSet<string> _pendingReplicateNetworkIDs = [];
	private readonly Dictionary<string, string> _pendingReplicateParentByNetworkID = [];
	private int _pendingReplicateScanIndex;

	public int InstanceLoadedCount = 1;
	public int InstanceToBeLoadedCount = 0;
	public event Action<int, int>? InstanceLoadedProgress;
	// Network IDs let us reject direct children; paths let us reject deeper descendants
	// after an ancestor was removed before its own replication packet arrived.
	private readonly BoundedNetworkTombstones _removedNetworkIDs = new();
	private readonly BoundedNetworkTombstones _removedPaths = new(comparer: StringComparer.Ordinal);
	private readonly HashSet<NetReplicateData> _worldReplicateSet = [];
	private readonly Dictionary<string,WeakReference<NetworkedObject>> _streamedOut = new(StringComparer.Ordinal);
	private readonly Queue<string> _streamedOutSweep = new();
	private readonly HashSet<string> _streamedOutSweepQueued = new(StringComparer.Ordinal);
	private sealed record NativeInstanceBatch(int Sequence, NetReplicateData[] Additions, string[] Removals,
		string AtomicRoot, bool AtomicDone);
	private NativeInstanceBatch? _pendingNativeInstanceBatch;
	private int _nativeInstanceSequence;
	private string? _stagedNativeRoot;
	private string? _stagedNativeParent;
	private TransformPayloadDto? _stagedNativePose;

	private static readonly bool _useNetworkLog = false;

	static NetworkReplicateSync()
	{
		_useNetworkLog = OS.HasFeature("netlog");
	}

	public override void Init()
	{
		SetProcess(true);
		base.Init();
	}

	public void SyncPlaceToPlayer(Player plr)
	{
		World game = NetService.Root;
		NetworkedObject[] netObjs = NetService.SelectNativeInstanceBaseline(plr);

		game.NetSendAllPropUpdate(plr.PeerID);

		SendChunk(netObjs, plr, true);
	}

	private bool IsCurrentReplicationWorld(World world)
	{
		return !IsDeleted
			&& !NetService.IsDeleted
			&& !NetService.IsShuttingDown
			&& ReferenceEquals(NetService.Root, world)
			&& !world.IsDeleted;
	}

	internal bool IsRemovedNetworkID(string networkID) => _removedNetworkIDs.Contains(networkID);

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private async void NetRecvChunk(byte[] rawBytes, bool isPlaceReplicate)
	{
		if (IsDeleted || NetService.IsDeleted || NetService.IsShuttingDown) return;
		World world = NetService.Root;
		try
		{
		// Wait frame for all deletion to finish
		await Globals.Singleton.WaitFrame();
		if (!IsCurrentReplicationWorld(world)) return;
		await Globals.Singleton.WaitFrame();
		if (!IsCurrentReplicationWorld(world)) return;

		NetReplicateData[] netObjsData = SerializeUtils.Deserialize<NetReplicateData[]>(ZstdCompressionUtils.Decompress(rawBytes))
			?? throw new InvalidOperationException("Replication snapshot decoded to null.");

		foreach (NetReplicateData data in netObjsData)
		{
			// If already exists, continue
			if (world.NetworkObjects.ContainsKey(data.NetworkID)) continue;
			if (isPlaceReplicate)
			{
				if (_worldReplicateSet.Add(data))
				{
					InstanceToBeLoadedCount += 1;
				}
			}
		}

		for (int chunkStart = 0; chunkStart < netObjsData.Length; chunkStart += PlaceReplicationChunkSize)
		{
			int chunkEnd = Math.Min(netObjsData.Length, chunkStart + PlaceReplicationChunkSize);
			for (int itemIndex = chunkStart; itemIndex < chunkEnd; itemIndex++)
			{
				NetReplicateData data = netObjsData[itemIndex];
				if (_useNetworkLog) { PT.Print($"[Net] [{NetService.LocalPeerID}] on the way {data.NodePath}"); }
				if (_removedNetworkIDs.Contains(data.NetworkID))
				{
					CountInstanceSkipped(data);
					continue;
				}

				if (data.ParentNodeID == null)
				{
					if (_useNetworkLog) { PT.Print($"[Net] [{NetService.LocalPeerID}] {data.NodePath} no parent"); }
					CountInstanceSkipped(data);
					continue;
				}

				string parentID = data.ParentNodeID;
				string parentPath = data.ParentNodePath;
				NetworkedObject? parentNode = world.GetNetObjectFromID(parentID);

				// Fallback to path;
				parentNode ??= world.GetNetObj(parentPath);

				if (!NetService.IsPlaceReplicationDone)
				{
					// Check for deleted parents
					bool removed = _removedNetworkIDs.Contains(parentID);
					for (int separator = parentPath.LastIndexOf('.'); !removed && separator >= 0;
						separator = parentPath.LastIndexOf('.', separator - 1))
						removed = _removedPaths.Contains(parentPath[..separator]);

					if (removed)
					{
						if (_useNetworkLog) { PT.Print($"[Net] [{NetService.LocalPeerID}] {data.NodePath} removed"); }
						CountInstanceSkipped(data);
						continue;
					}
				}

				if (parentNode != null)
				{
					if (_useNetworkLog) { PT.Print($"[Net] [{NetService.LocalPeerID}] Chunk Replicate {data.NodePath}"); }
					parentNode?.RecvReplicate(data);
				}
				else
				{
					if (_useNetworkLog) { PT.Print($"[Net] [{NetService.LocalPeerID}] Pending {data.NodePath}"); }
					QueuePendingReplicate(parentID, data);
				}
			}
			// hope and prayers
			await Globals.Singleton.WaitFrame();
			if (!IsCurrentReplicationWorld(world)) return;
		}
		if (isPlaceReplicate && _worldReplicateSet.Count == 0) NetService.NetWorldSyncd();
		}
		catch (Exception ex)
		{
			FailReplication("snapshot", ex);
		}
	}

	private void FailReplication(string operation, Exception exception)
	{
		PT.PrintErr($"[Net] Failed to process {operation} replication: ", exception);
		if (!NetService.IsDisconnected)
		{
			NetService.DisconnectSelf("Invalid world replication data. Please rejoin.", DisconnectionCodeEnum.NetInstanceFailure);
		}
	}

	private void QueuePendingReplicate(string parentID, NetReplicateData data)
	{
		if (!_pendingReplicateNetworkIDs.Add(data.NetworkID)) return;
		if (_pendingReplicateNetworkIDs.Count > MaxPendingReplicateObjects
			|| (!_pendingReplicates.ContainsKey(parentID) && _pendingReplicates.Count >= MaxPendingReplicateParents))
		{
			_pendingReplicateNetworkIDs.Remove(data.NetworkID);
			NetService.DisconnectSelf("Out-of-order object replication exceeded its memory budget. Please rejoin.",
				DisconnectionCodeEnum.NetInstanceFailure);
			return;
		}
		List<NetReplicateData> pending = GetPendingReplicates(parentID);
		Dictionary<string, int> indices = _pendingReplicateIndicesByParent[parentID];
		indices[data.NetworkID] = pending.Count;
		pending.Add(data);
		_pendingReplicateParentByNetworkID[data.NetworkID] = parentID;
	}

	public void SendChunk(NetworkedObject[] netObjs, Player plr, bool isPlaceReplicate = false)
	{
		NetService.TransformSync.SendChunk(netObjs, plr);
		byte[] rawData = ZstdCompressionUtils.Compress(SerializeUtils.Serialize(
			PackNetObjs(netObjs, NetService.UsesNativeTerrainChunks(plr.PeerID))));

		RpcId(plr.PeerID, nameof(NetRecvChunk), rawData, isPlaceReplicate);
	}

	// Fallsafe for pending replicates
	public override void Process(double delta)
	{
		base.Process(delta);

		// Debugging magic key
		if (Input.IsActionJustPressed("magic"))
		{
			foreach (var item in _worldReplicateSet)
			{
				PT.Print(item.NodePath, " netID: ", item.NetworkID);
			}
		}

		// Check for pending replications
		if (_pendingReplicates.Count == 0)
		{
			SetProcess(false);
			return;
		}

		int examined = 0;
		int initialPendingCount = _pendingReplicateScanOrder.Count;
		while (examined < initialPendingCount && examined < MaxPendingParentLookupsPerFrame && _pendingReplicateScanOrder.Count > 0)
		{
			if (_pendingReplicateScanIndex >= _pendingReplicateScanOrder.Count) _pendingReplicateScanIndex = 0;
			string key = _pendingReplicateScanOrder[_pendingReplicateScanIndex++];
			if (_pendingReplicateScanIndex >= _pendingReplicateScanOrder.Count) _pendingReplicateScanIndex = 0;
			examined++;
			if (!_pendingReplicates.ContainsKey(key)) continue;
			NetworkedObject? node = NetService.Root.GetNetObjectFromID(key);
			if (node != null)
			{
				CheckLeftoverReplication(node);
			}
		}

		if (_pendingReplicates.Count == 0)
		{
			SetProcess(false);
		}
	}

	public void BroadcastChunk(NetworkedObject[] netObjs)
	{
		if (NetService.NetworkMode != NetworkModeEnum.Client) return;
		NetService.RecordHannabonBrowserChunk(netObjs);
		NetService.TransformSync.BroadcastChunk(netObjs);
		if (NetService.IsServer)
		{
			SendTerrainAwareReplication(nameof(NetRecvChunk),
				omitArchive => [ZstdCompressionUtils.Compress(SerializeUtils.Serialize(PackNetObjs(netObjs, omitArchive))), false]);
			return;
		}
		byte[] rawData = ZstdCompressionUtils.Compress(SerializeUtils.Serialize(PackNetObjs(netObjs, false)));

		//GD.PushWarning("Broadcast chunk ", netObjs.Length);

		Rpc(nameof(NetRecvChunk), rawData, false);
	}

	public static void MarkChunkOverride(NetworkedObject[] netObjs)
	{
		foreach (NetworkedObject item in netObjs)
		{
			item.ChunkBroadcastOverride = true;
		}
	}

	private static NetReplicateData[] PackNetObjs(IReadOnlyList<NetworkedObject> netObjs, bool omitTerrainArchive)
	{
		return PackNetObjs(netObjs, 0, netObjs.Count, omitTerrainArchive);
	}

	private static NetReplicateData[] PackNetObjs(IReadOnlyList<NetworkedObject> netObjs, int start, int count, bool omitTerrainArchive)
	{
		NetReplicateData[] netObjsData = new NetReplicateData[count];
		int packedCount = 0;

		int end = start + count;
		for (int i = start; i < end; i++)
		{
			NetworkedObject netObj = netObjs[i];
			if (netObj.IsDeleted || !GodotObject.IsInstanceValid(netObj.GDNode) || netObj.GDNode.IsQueuedForDeletion()) continue;
			// If no sync, continue
			if (netObj.GetType().IsDefinedCached(typeof(NoSyncAttribute), false)) continue;

			if (!netObj.ShouldReplicate) continue;

			NetReplicateData data = netObj.GetNetReplicateData(omitTerrainArchive);
			data.IsSyncOnce = true;
			netObjsData[packedCount++] = data;
			if (_useNetworkLog) { PT.Print($"[Net] Packing {netObj.Name}"); }
		}

		if (packedCount != netObjsData.Length) Array.Resize(ref netObjsData, packedCount);
		return netObjsData;
	}

	private void CheckLeftoverReplication(NetworkedObject node)
	{
		// Use the same remove-before-callback path as normal object arrival.
		FlushPendingReplicates(node);
	}

	private void RemovePendingParent(string netID)
	{
		_pendingReplicates.Remove(netID);
		_pendingReplicateIndicesByParent.Remove(netID);
		if (!_pendingReplicateScanIndices.Remove(netID, out int index)) return;
		int lastIndex = _pendingReplicateScanOrder.Count - 1;
		if (index != lastIndex)
		{
			string movedID = _pendingReplicateScanOrder[lastIndex];
			_pendingReplicateScanOrder[index] = movedID;
			_pendingReplicateScanIndices[movedID] = index;
		}
		_pendingReplicateScanOrder.RemoveAt(lastIndex);
		if (index < _pendingReplicateScanIndex) _pendingReplicateScanIndex--;
		if (_pendingReplicateScanIndex >= _pendingReplicateScanOrder.Count) _pendingReplicateScanIndex = 0;
	}

	private List<NetReplicateData> GetPendingReplicates(string parentID)
	{
		if (!_pendingReplicates.TryGetValue(parentID, out List<NetReplicateData>? value))
		{
			value = [];
			_pendingReplicates[parentID] = value;
			_pendingReplicateIndicesByParent[parentID] = new(StringComparer.Ordinal);
			_pendingReplicateScanIndices[parentID] = _pendingReplicateScanOrder.Count;
			_pendingReplicateScanOrder.Add(parentID);
		}

		SetProcess(true);
		return value;
	}

	private bool RemovePendingChild(string parentID, string networkID, out NetReplicateData removed)
	{
		removed = default;
		if (!_pendingReplicates.TryGetValue(parentID, out List<NetReplicateData>? pending)
			|| !_pendingReplicateIndicesByParent.TryGetValue(parentID, out Dictionary<string, int>? indices)
			|| !indices.Remove(networkID, out int index)) return false;

		removed = pending[index];
		int last = pending.Count - 1;
		if (index != last)
		{
			NetReplicateData moved = pending[last];
			pending[index] = moved;
			indices[moved.NetworkID] = index;
		}
		pending.RemoveAt(last);
		if (pending.Count == 0) RemovePendingParent(parentID);
		return true;
	}

	private void RemovePendingSubtree(string rootID)
	{
		Stack<string> parents = new();
		parents.Push(rootID);
		while (parents.TryPop(out string? parentID))
		{
			if (!_pendingReplicates.TryGetValue(parentID, out List<NetReplicateData>? children)) continue;
			string[] childIDs = children.Select(child => child.NetworkID).ToArray();
			foreach (string childID in childIDs)
			{
				if (!RemovePendingChild(parentID, childID, out NetReplicateData child)) continue;
				_pendingReplicateNetworkIDs.Remove(childID);
				_pendingReplicateParentByNetworkID.Remove(childID);
				_removedNetworkIDs.Add(childID);
				if (!string.IsNullOrEmpty(child.NodePath)) _removedPaths.Add(child.NodePath);
				CountInstanceSkipped(child);
				parents.Push(childID);
			}
		}
	}

	internal void CountInstanceLoaded(NetworkedObject? obj)
	{
		if (obj != null)
		{
			// If object is not from world replicate, return
			if (!_worldReplicateSet.Remove(new() { NetworkID = obj.NetworkedObjectID })) return;
		}
		CountInstanceLoadedCore();
	}

	private void CountInstanceSkipped(NetReplicateData data)
	{
		if (!_worldReplicateSet.Remove(data)) return;
		CountInstanceLoadedCore();
	}

	private void CountInstanceLoadedCore()
	{
		InstanceLoadedCount += 1;
		if (InstanceToBeLoadedCount != 0 && !NetService.IsPlaceReplicationDone)
		{
			InstanceLoadedProgress?.Invoke(InstanceLoadedCount, InstanceToBeLoadedCount);

			if (_worldReplicateSet.Count == 0)
			{
				NetService.NetWorldSyncd();
			}
		}
	}

	public void SendNetReplicate(NetworkedObject netObj, bool isSyncOnce = false)
	{
		// if not client, return
		if (NetService.NetworkMode != NetworkModeEnum.Client) return;

		// don't sync if not ready
		if (!netObj.Root.IsLoaded) return;

		// If should not replicate, return
		if (netObj.IsDeleted || !netObj.ShouldReplicate) return;
		NetService.RecordHannabonBrowserCreate(netObj);

		if (_useNetworkLog) { PT.Print($"[Net] Send Replicate {netObj.Name}"); }

		if (netObj is Dynamic dyn)
		{
			NetService.TransformSync.SendUpdateTransform(dyn, true);
		}

		byte[] Encode(bool omitArchive)
		{
			NetReplicateData netdata = netObj.GetNetReplicateData(omitArchive);
			netdata.IsSyncOnce = isSyncOnce;
			return SerializeUtils.Serialize(netdata);
		}

		if (NetService.IsServer)
			SendTerrainAwareReplication(nameof(NetRecvReplicate), omitArchive => [Encode(omitArchive)]);
		else
			Rpc(nameof(NetRecvReplicate), Encode(false));
	}

	private void SendTerrainAwareReplication(string method, Func<bool, object?[]> encode)
	{
		if (NetService.NetInstance == null) return;
		object?[]? chunkArgs = null;
		object?[]? legacyArgs = null;
		foreach (int peer in NetService.NetInstance.PeerIds)
		{
			if (peer == NetService.LocalPeerID || NetService.IsHannabonBrowserPeer(peer)
				|| NetService.HasNativeInstanceStream(peer)) continue;
			var args = NetService.UsesNativeTerrainChunks(peer)
				? (chunkArgs ??= encode(true))
				: (legacyArgs ??= encode(false));
			RpcId(peer, method, args);
		}
	}

	internal void SendNativeInstanceDelta(Player player,int sequence,NetworkedObject[] additions,string[] removals,
		string atomicRoot,bool atomicDone)
	{
		var packed = PackNetObjs(additions, true);
		byte[] data=ZstdCompressionUtils.Compress(SerializeUtils.Serialize(packed));
		RpcId(player.PeerID,nameof(NetRecvNativeInstanceDelta),sequence,data,removals,atomicRoot,atomicDone);
		if (packed.Length!=0) NetService.TransformSync.SendChunk(additions,player);
	}

	internal const int NativeInstanceDeltaWireId = 1_000_020;
	[NetRpc(AuthorityMode.Server, WireId=NativeInstanceDeltaWireId)]
	private void NetRecvNativeInstanceDelta(int sequence,byte[] data,string[] removals,string atomicRoot,bool atomicDone)
	{
		if (NetService.IsServer || !NetService.NativeInstanceStreamingClient || !NetService.IsPlaceReplicationDone) return;
		try
		{
			if (_pendingNativeInstanceBatch != null
				|| sequence!=(_nativeInstanceSequence==int.MaxValue?1:_nativeInstanceSequence+1) || removals.Length>128
				|| atomicRoot.Length>256 || atomicDone&&atomicRoot.Length==0
				|| _stagedNativeRoot!=null&&_stagedNativeRoot!=atomicRoot)
				throw new InvalidOperationException("Invalid instance stream sequence.");
			var additions=SerializeUtils.Deserialize<NetReplicateData[]>(ZstdCompressionUtils.Decompress(data));
			if (additions==null || additions.Length>64) throw new InvalidOperationException("Invalid instance stream batch.");
			var batch = new NativeInstanceBatch(sequence, additions, removals, atomicRoot, atomicDone);
			// The authority sends admissions and their local poses on the same reliable
			// channel. Wait for both before attaching objects or acknowledging the batch.
			if (additions.Length != 0) _pendingNativeInstanceBatch = batch;
			else ApplyNativeInstanceDelta(batch, []);
		}
		catch (Exception ex) { FailReplication("instance stream",ex); }
	}

	internal bool TryApplyNativeInstancePoses(NetBatchTransformData[] transforms)
	{
		if (_pendingNativeInstanceBatch is not { } batch) return false;
		_pendingNativeInstanceBatch = null;
		try
		{
			if (transforms.Length > 64) throw new InvalidOperationException("Invalid instance stream poses.");
			ApplyNativeInstanceDelta(batch, transforms);
		}
		catch (Exception ex) { FailReplication("instance stream",ex); }
		return true;
	}

	private void ApplyNativeInstanceDelta(NativeInstanceBatch batch, NetBatchTransformData[] transforms)
	{
		var (sequence, additions, removals, atomicRoot, atomicDone) = batch;
		var poses = new Dictionary<string, TransformPayloadDto>(transforms.Length, StringComparer.Ordinal);
		foreach (var transform in transforms)
			if (!string.IsNullOrEmpty(transform.NetID) && TransformAuthority.ValidPayload(transform.Value))
				poses[transform.NetID] = TransformPayloadDto.FromArray(transform.Value);

		if (TraceNativeInstanceStream)
			PT.Print($"Native Instance apply: sequence={sequence}, additions={additions.Length}, removals={removals.Length}, atomic={atomicRoot}");
		foreach (var item in additions)
		{
			if (IsRemovedNetworkID(item.NetworkID)) continue;
			var parent=NetService.Root.GetNetObjectFromID(item.ParentNodeID);
			if (parent==null) throw new InvalidOperationException("Instance stream arrived before its parent.");
			poses.TryGetValue(item.NetworkID, out var pose);
			if (item.NetworkID==atomicRoot)
			{
				_stagedNativeRoot=atomicRoot;
				_stagedNativeParent=item.ParentNodeID;
				_stagedNativePose=pose;
				parent=NetService.Root.TemporaryContainer
					?? throw new InvalidOperationException("Atomic staging container is missing.");
			}
			if (_streamedOut.Remove(item.NetworkID,out var weak) && weak.TryGetTarget(out var dormant) && !dormant.IsDeleted)
				dormant.SetNativeStreamDormant(false);
			parent.RecvReplicate(item, pose);
		}
		if (atomicDone)
		{
			if (_stagedNativeRoot==atomicRoot && NetService.Root.GetNetObjectFromID(atomicRoot) is Dynamic model)
			{
				model.NetworkParent=NetService.Root.GetNetObjectFromID(_stagedNativeParent!);
				if (_stagedNativePose is { } pose) NetService.TransformSync.ApplyNativeAdmissionPose(model, pose);
			}
			_stagedNativeRoot=null;
			_stagedNativeParent=null;
			_stagedNativePose=null;
		}
		foreach (string id in removals)
		{
			var obj=NetService.Root.GetNetObjectFromID(id);
			if (obj==null || ReferenceEquals(obj,NetService.Root)) continue;
			obj.NetworkParent=null;
			obj.SetNativeStreamDormant(true);
			_streamedOut[id]=new(obj);
			if (_streamedOutSweepQueued.Add(id)) _streamedOutSweep.Enqueue(id);
			NetService.TransformSync.DropNativeStreamTransform(id);
			NetService.PropSync.DropNativeStreamProps(id,obj);
		}
		int inspect=Math.Min(16,_streamedOutSweep.Count);
		for (int i=0;i<inspect&&_streamedOutSweep.TryDequeue(out string? id);i++)
		{
			if (_streamedOut.TryGetValue(id,out var reference) && reference.TryGetTarget(out _))
				_streamedOutSweep.Enqueue(id);
			else
			{
				_streamedOut.Remove(id);
				_streamedOutSweepQueued.Remove(id);
			}
		}
		_nativeInstanceSequence=sequence;
		NetService.AcknowledgeNativeInstances(sequence);
		if (TraceNativeInstanceStream) PT.Print($"Native Instance applied: sequence={sequence}");
	}

	public void SendNetReplicateRemove(NetworkedObject netobj, long peerID = -1)
	{
		NetService.RecordHannabonBrowserRemove(netobj);
		if (peerID != -1)
		{
			RpcId((int)peerID, nameof(NetRecvReplicateRemove), netobj.NetworkedObjectID);
		}
		else
		{
			Rpc(nameof(NetRecvReplicateRemove), netobj.NetworkedObjectID);
		}
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private async void NetRecvReplicate(byte[] data)
	{
		// Ignore if from server itself
		if (NetService.IsServer) return;
		if (IsDeleted || NetService.IsDeleted || NetService.IsShuttingDown) return;
		World world = NetService.Root;
		try
		{
		await Globals.Singleton.WaitFrame();
		if (!IsCurrentReplicationWorld(world)) return;
		NetReplicateData replicateData = SerializeUtils.Deserialize<NetReplicateData>(data)!;
		if (_removedNetworkIDs.Contains(replicateData.NetworkID)) return;
		string parentID = replicateData.ParentNodeID;
		string parentNodePath = replicateData.ParentNodePath;

		if (_useNetworkLog) { PT.Print($"[Net] Recv Replicate {replicateData.NodePath}"); }

		NetworkedObject? parent = world.GetNetObjectFromID(parentID);

		// Fallback to path
		parent ??= world.GetNetObj(parentNodePath);

		if (parent != null)
		{
			if (parent.NetworkedObjectID == replicateData.NetworkID)
				throw new InvalidOperationException("An object cannot replicate as its own child.");
			parent.RecvReplicate(replicateData);
		}
		else
		{
			// Parent not ready yet → queue
			if (_useNetworkLog) { PT.Print($"[Net] [?] Pending {replicateData.NodePath}"); }
			QueuePendingReplicate(parentID, replicateData);
		}
		}
		catch (Exception ex)
		{
			FailReplication("incremental", ex);
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRecvReplicateRemove(string nodePath)
	{
		if (NetService.IsServer) return;
		NetworkedObject? targetObj = NetService.Root.GetNetObjectFromID(nodePath);
		if (_streamedOut.Remove(nodePath,out var weak) && weak.TryGetTarget(out var dormant))
			targetObj ??= dormant;

		// Add removed reference if replicating
		if (!NetService.IsPlaceReplicationDone)
		{
			if (!string.IsNullOrEmpty(targetObj?.NetworkPath)) _removedPaths.Add(targetObj.NetworkPath);
		}
		_removedNetworkIDs.Add(nodePath);
		NetService.TransformSync.ForgetNetworkObject(nodePath);
		NetService.PropSync.ForgetNetworkObject(nodePath, targetObj);
		if (_pendingReplicateParentByNetworkID.Remove(nodePath, out string? pendingParentID)
			&& RemovePendingChild(pendingParentID, nodePath, out NetReplicateData removedPending))
		{
			_pendingReplicateNetworkIDs.Remove(nodePath);
			if (!string.IsNullOrEmpty(removedPending.NodePath)) _removedPaths.Add(removedPending.NodePath);
			CountInstanceSkipped(removedPending);
		}
		RemovePendingSubtree(nodePath);

		// If target still exists, remove
		if (targetObj != null)
		{
			if (_useNetworkLog) { PT.Print($"[Net] [-] Remove {targetObj.NetworkPath}"); }
			targetObj.ForceDelete();
		}
		else
		{
			if (_useNetworkLog) { PT.Print($"[Net] [-] [?] Net Obj doesn't exist {nodePath}"); }
		}
	}

	// Flush pending replicates
	public void FlushPendingReplicates(NetworkedObject netObj)
	{
		string netID = netObj.NetworkedObjectID;
		if (_pendingReplicates.TryGetValue(netID, out List<NetReplicateData>? queued))
		{
			RemovePendingParent(netID);
			foreach (NetReplicateData item in queued)
			{
				_pendingReplicateNetworkIDs.Remove(item.NetworkID);
				_pendingReplicateParentByNetworkID.Remove(item.NetworkID);
			}
			if (_useNetworkLog) { PT.Print($"[Net] [{NetService.LocalPeerID}] Resolve Pending {netID}"); }
			foreach (NetReplicateData r in queued)
			{
				if (_useNetworkLog) { PT.Print($"[Net] [{NetService.LocalPeerID}] {netID} Resolve Pending Replicate {r.Name}"); }

				if (!_removedNetworkIDs.Contains(r.NetworkID))
				{
					netObj.RecvReplicate(r);
				}
			}
		}
	}

	public override void PreDelete()
	{
		SetProcess(false);
		_pendingReplicates.Clear();
		_pendingReplicateIndicesByParent.Clear();
		_pendingReplicateScanOrder.Clear();
		_pendingReplicateScanIndices.Clear();
		_pendingReplicateNetworkIDs.Clear();
		_pendingReplicateParentByNetworkID.Clear();
		_pendingReplicateScanIndex = 0;
		_removedPaths.Clear();
		_removedNetworkIDs.Clear();
		_worldReplicateSet.Clear();
		_streamedOut.Clear();
		_streamedOutSweep.Clear();
		_streamedOutSweepQueued.Clear();
		_pendingNativeInstanceBatch = null;
		_stagedNativePose = null;
		InstanceLoadedProgress = null;
		base.PreDelete();
	}
}
