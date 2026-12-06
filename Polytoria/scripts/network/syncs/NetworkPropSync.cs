// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using MemoryPack;
using Polytoria.Attributes;
using Polytoria.Client.Networking;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Data;
using Polytoria.Datamodel.Services;
using Polytoria.Shared;
using Polytoria.Utils;
using Polytoria.Utils.DTOs;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using static Polytoria.Datamodel.Services.NetworkService;

namespace Polytoria.Networking.Synchronizers;

[Internal, NoSync]
public sealed partial class NetworkPropSync : Instance
{
	private const int MaxRememberedRemovedNetworkIDs = 65536;
	private const int MaxQueuedBatchBroadcasts = 65536;
	// NetworkInstance rejects any single queued action above this byte budget.
	// A property value at/above this size cannot be relayed as a valid action,
	// so reject it before allocating the decoded property graph.
	// Keep 1 MiB for the RPC envelope and property/object identifiers. The
	// transport's 8 MiB action limit applies to the fully serialized packet.
	internal const int MaxReplicatedPropertyValueBytes = 7 * 1024 * 1024;

	internal static bool IsReplicatedPropertyValueSizeAllowed(int byteCount) =>
		byteCount >= 0 && byteCount < MaxReplicatedPropertyValueBytes;

	internal NetworkService NetService = null!;

	// Queue of pending prop updates (waiting for their NetworkedObject to spawn)
	private readonly PendingPropertyUpdates _pendingProps = new();
	private readonly HashSet<string> _removedNetworkIDs = [];
	private PendingObjectReferences? _streamResolvedRefs;
	private readonly Queue<string> _removedNetworkIDOrder = [];

	// Queue of pending references (waiting for recipient to spawn)
	private readonly PendingObjectReferences _pendingRefs = new();
	private bool _pendingReferenceLimitWarningLogged;
	internal IReadOnlyDictionary<NetPropNetworkedObjectRef, NetworkedObject> PendingRefs => _pendingRefs.Entries;

	// Batch broadcasts list
	private readonly Dictionary<BatchBroadcastKey, BatchBroadcastData> _batchBroadcasts = [];
	private double _batchTimer = 0.0;

	private static readonly bool _useNetworkLog = false;

	static NetworkPropSync()
	{
		_useNetworkLog = OS.HasFeature("netlog");
	}

	public override void Init()
	{
		SetProcess(true);
		base.Init();
	}

	public override void Process(double delta)
	{
		base.Process(delta);
		if (NetService.IsServer)
		{
			NetService.AdvanceHannabonBrowserSendWindows();
			if (TransformBatchCadence.Advance(ref _batchTimer, delta))
			{
				if (_batchBroadcasts.Count > 0)
					BroadcastBatchedProps();
				_batchBroadcasts.Clear();
				NetService.FlushHannabonBrowserState(periodic: true);
			}
		}
	}

	public override void PreDelete()
	{
		SetProcess(false);
		_pendingProps.Clear();
		_removedNetworkIDs.Clear();
		_streamResolvedRefs?.Clear();
		_removedNetworkIDOrder.Clear();
		_pendingRefs.Clear();
		_pendingReferenceLimitWarningLogged = false;
		_batchBroadcasts.Clear();
		base.PreDelete();
	}

	public static T DeserializeRpcArg<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(byte[] data)
	{
		try
		{
			return SerializeUtils.Deserialize<T>(data)!;
		}
		catch (Exception ex)
		{
			PT.PrintErr("Failed to deserialize RPC argument: ", ex);
			throw;
		}
	}

	public static byte[] SerializePropValue(object? propValue)
	{
		if (propValue == null)
		{
			return [];
		}

		if (propValue is Vector2 v2) propValue = new Vector2Dto(v2);
		else if (propValue is Vector3 v3) propValue = new Vector3Dto(v3);
		else if (propValue is Quaternion q) propValue = new UnitQuaternionUInt64Dto(q);
		else if (propValue is Color c) propValue = new ColorDto(c);
		else if (propValue is Transform3D t) propValue = new Transform3DDto(t);
		else if (propValue is ColorSeries cs) propValue = new ColorSeriesDto(cs);
		else if (propValue is NumberSeries ns) propValue = new NumberSeriesDto(ns);
		else if (propValue is NumberRange nr) propValue = new NumberRangeDto(nr);
		else if (propValue is UIScale us) propValue = new UIScaleDto(us);
		else if (propValue is Variant v) propValue = new VariantDto(v);

		Type propType = propValue.GetType();

		if (propType.IsEnum)
		{
			// Enums serialized as int
			int intValue = Convert.ToInt32(propValue);
			return SerializeUtils.Serialize(intValue);
		}

		return SerializeUtils.Serialize(propType, propValue);
	}

	public static object? DeserializePropValue(byte[] data, Type targetType)
	{
		if (data.Length == 0)
		{
			return null;
		}
		if (targetType.IsAssignableTo(typeof(NetworkedObject)))
		{
			if (data.Length == 0)
			{
				return null;
			}

			NetPropNetworkedObjectRef nref = SerializeUtils.Deserialize<NetPropNetworkedObjectRef>(
				data
			)!;

			return nref;
		}

		object? intermediateValue = null;

		if (targetType == typeof(Vector2))
		{
			Vector2Dto? dto = SerializeUtils.Deserialize<Vector2Dto?>(data);
			if (dto != null) intermediateValue = dto.ToVector2();
		}
		else if (targetType == typeof(Vector3))
		{
			Vector3Dto? dto = SerializeUtils.Deserialize<Vector3Dto?>(data);
			if (dto != null) intermediateValue = dto.ToVector3();
		}
		else if (targetType == typeof(Quaternion))
		{
			UnitQuaternionUInt64Dto? dto = SerializeUtils.Deserialize<UnitQuaternionUInt64Dto?>(data);
			if (dto != null) intermediateValue = dto.ToQuaternion();
		}
		else if (targetType == typeof(Color))
		{
			ColorDto? dto = SerializeUtils.Deserialize<ColorDto?>(data);
			if (dto != null) intermediateValue = dto.ToColor();
		}
		else if (targetType == typeof(Transform3D))
		{
			Transform3DDto? dto = SerializeUtils.Deserialize<Transform3DDto?>(data);
			if (dto != null) intermediateValue = dto.ToTransform3D();
		}
		else if (targetType == typeof(ColorSeries))
		{
			ColorSeriesDto? dto = SerializeUtils.Deserialize<ColorSeriesDto?>(data);
			if (dto != null) intermediateValue = dto.ToColorRange();
		}
		else if (targetType == typeof(NumberSeries))
		{
			NumberSeriesDto? dto = SerializeUtils.Deserialize<NumberSeriesDto?>(data);
			if (dto != null) intermediateValue = dto.ToNumberSeries();
		}
		else if (targetType == typeof(NumberRange))
		{
			NumberRangeDto? dto = SerializeUtils.Deserialize<NumberRangeDto?>(data);
			if (dto != null) intermediateValue = dto.ToNumberRange();
		}
		else if (targetType == typeof(UIScale))
		{
			UIScaleDto? dto = SerializeUtils.Deserialize<UIScaleDto?>(data);
			if (dto != null) intermediateValue = dto.ToUIScale();
		}
		else if (targetType == typeof(Variant))
		{
			VariantDto? dto = SerializeUtils.Deserialize<VariantDto?>(data);
			if (dto != null) intermediateValue = dto.ToVariant();
		}
		else
		{
			// Standard source-generated type info
			if (targetType.IsEnum)
			{
				int enumValue = SerializeUtils.Deserialize<int>(data);
				if (Enum.IsDefined(targetType, enumValue))
				{
					intermediateValue = Enum.ToObject(targetType, enumValue);
				}
				else
				{
					PT.PrintErr("Enum not defined: ", targetType.Name, ": ", enumValue);
					return null;
				}
			}
			else
			{
				try
				{
					intermediateValue = SerializeUtils.Deserialize(targetType, data);
				}
				catch (Exception ex)
				{
					PT.PrintErr(ex);
					return null;
				}
			}
		}

		return intermediateValue;
	}

	public static async Task<byte[]> SerializePropValueAsync(object? propValue)
	{
		if (propValue == null)
		{
			return [];
		}
		if (propValue is Vector2 v2) propValue = new Vector2Dto(v2);
		else if (propValue is Vector3 v3) propValue = new Vector3Dto(v3);
		else if (propValue is Quaternion q) propValue = new UnitQuaternionUInt64Dto(q);
		else if (propValue is Color c) propValue = new ColorDto(c);
		else if (propValue is Transform3D t) propValue = new Transform3DDto(t);
		else if (propValue is ColorSeries cs) propValue = new ColorSeriesDto(cs);
		else if (propValue is NumberSeries ns) propValue = new NumberSeriesDto(ns);
		else if (propValue is NumberRange nr) propValue = new NumberRangeDto(nr);
		else if (propValue is UIScale us) propValue = new UIScaleDto(us);
		else if (propValue is Variant v) propValue = new VariantDto(v);
		Type propType = propValue.GetType();

		using var ms = new MemoryStream();
		if (propType.IsEnum)
		{
			// Enums serialized as int
			int intValue = Convert.ToInt32(propValue);
			await SerializeUtils.SerializeAsync(ms, intValue);
		}
		else
		{
			await SerializeUtils.SerializeAsync(propType, ms, propValue);
		}
		return ms.ToArray();
	}

	public static async Task<object?> DeserializePropValueAsync(byte[] data, Type targetType)
	{
		if (data.Length == 0)
		{
			return null;
		}
		using MemoryStream mem = new(data);
		if (targetType.IsAssignableTo(typeof(NetworkedObject)))
		{
			if (data.Length == 0)
			{
				return null;
			}
			NetPropNetworkedObjectRef? nref = await SerializeUtils.DeserializeAsync<NetPropNetworkedObjectRef>(
				mem
			)!;
			return nref;
		}
		object? intermediateValue = null;
		if (targetType == typeof(Vector2))
		{
			Vector2Dto? dto = await SerializeUtils.DeserializeAsync<Vector2Dto?>(mem);
			if (dto != null) intermediateValue = dto.ToVector2();
		}
		else if (targetType == typeof(Vector3))
		{
			Vector3Dto? dto = await SerializeUtils.DeserializeAsync<Vector3Dto?>(mem);
			if (dto != null) intermediateValue = dto.ToVector3();
		}
		else if (targetType == typeof(Quaternion))
		{
			UnitQuaternionUInt64Dto? dto = await SerializeUtils.DeserializeAsync<UnitQuaternionUInt64Dto?>(mem);
			if (dto != null) intermediateValue = dto.ToQuaternion();
		}
		else if (targetType == typeof(Color))
		{
			ColorDto? dto = await SerializeUtils.DeserializeAsync<ColorDto?>(mem);
			if (dto != null) intermediateValue = dto.ToColor();
		}
		else if (targetType == typeof(Transform3D))
		{
			Transform3DDto? dto = await SerializeUtils.DeserializeAsync<Transform3DDto?>(mem);
			if (dto != null) intermediateValue = dto.ToTransform3D();
		}
		else if (targetType == typeof(ColorSeries))
		{
			ColorSeriesDto? dto = await SerializeUtils.DeserializeAsync<ColorSeriesDto?>(mem);
			if (dto != null) intermediateValue = dto.ToColorRange();
		}
		else if (targetType == typeof(NumberSeries))
		{
			NumberSeriesDto? dto = await SerializeUtils.DeserializeAsync<NumberSeriesDto?>(mem);
			if (dto != null) intermediateValue = dto.ToNumberSeries();
		}
		else if (targetType == typeof(NumberRange))
		{
			NumberRangeDto? dto = await SerializeUtils.DeserializeAsync<NumberRangeDto?>(mem);
			if (dto != null) intermediateValue = dto.ToNumberRange();
		}
		else if (targetType == typeof(UIScale))
		{
			UIScaleDto? dto = await SerializeUtils.DeserializeAsync<UIScaleDto?>(mem);
			if (dto != null) intermediateValue = dto.ToUIScale();
		}
		else if (targetType == typeof(Variant))
		{
			VariantDto? dto = await SerializeUtils.DeserializeAsync<VariantDto?>(mem);
			if (dto != null) intermediateValue = dto.ToVariant();
		}
		else
		{
			// Standard source-generated type info
			if (targetType.IsEnum)
			{
				int enumValue = await SerializeUtils.DeserializeAsync<int>(mem);
				if (Enum.IsDefined(targetType, enumValue))
				{
					intermediateValue = Enum.ToObject(targetType, enumValue);
				}
				else
				{
					PT.PrintErr("Enum not defined: ", targetType.Name, ": ", enumValue);
					return null;
				}
			}
			else
			{
				try
				{
					intermediateValue = await SerializeUtils.DeserializeAsync(targetType, mem);
				}
				catch (Exception ex)
				{
					PT.PrintErr(ex);
					return null;
				}
			}
		}
		return intermediateValue;
	}

	public void BroadcastPropUpdate(NetworkedObject netObj, PropSyncProp prop, object? propValue, bool unreliable)
	{
		if (netObj.IsDeleted || !netObj.ShouldReplicate) return;
		if (!netObj.IsNetworkReady) return;
		if (!netObj.Root.IsLoaded) return;
		NetService.RecordHannabonBrowserProperty(netObj, prop.Name, propValue);

		if (propValue is NetworkedObject nobj)
		{
			propValue = nobj.GetObjectRef();
			if (propValue == null)
			{
				return;
			}
		}
		string netID = netObj.NetworkedObjectID;
		long sequence = netObj.GetSequenceForProp(prop.Name);
		// The browser record above is the authority path for browser peers.
		// Native peers joining later receive the current value in their snapshot.
		if (NetService.NetInstance is not { } network || !network.HasNativeRpcBroadcastRecipients()) return;
		byte[] data = prop.Serialize(propValue);

		QueueBatchBroadcast(new() { NetID = netID, PropName = prop.Name, PropValueRaw = data, IsUnreliable = unreliable, ExcludePeer = -1, Sequence = sequence });
	}

	public void NetSendAllPropUpdate(NetworkedObject netObj, int toPeerId)
	{
		if (netObj.IsDeleted || !netObj.ShouldReplicate || !netObj.IsNetworkReady) return;
		NetPropReplicateData[] propData = netObj.GetNetPropReplicateData();
		string netID = netObj.NetworkedObjectID;

		RpcId(toPeerId, nameof(NetRecvPropUpdateBatch), netID, SerializeUtils.Serialize(propData));
	}

	public void BroadcastPropUpdateToServer(NetworkedObject netObj, PropSyncProp prop, object? propValue, bool unreliable)
	{
		if (netObj.IsDeleted || !netObj.ShouldReplicate) return;
		if (!netObj.IsNetworkReady) return;
		if (!netObj.Root.IsLoaded) return;

		if (!CheckPropHasAuthority(prop, netObj, NetService.LocalPeerID)) return;

		if (propValue is NetworkedObject nobj)
		{
			propValue = nobj.GetObjectRef();
			if (propValue == null)
			{
				return;
			}
		}
		string netID = netObj.NetworkedObjectID;
		byte[] data = prop.Serialize(propValue);

		if (unreliable)
		{
			RpcId(1, nameof(NetRecvPropUpdateToServerUnreliable), netID, prop.Name, data);
		}
		else
		{
			RpcId(1, nameof(NetRecvPropUpdateToServer), netID, prop.Name, data);
		}
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetRecvPropUpdateToServer(string netID, string propName, byte[] propValueRaw)
	{
		RecvPropUpdateToServer(RemoteSenderId, netID, propName, propValueRaw, false);
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Unreliable)]
	private void NetRecvPropUpdateToServerUnreliable(string netID, string propName, byte[] propValueRaw)
	{
		RecvPropUpdateToServer(RemoteSenderId, netID, propName, propValueRaw, true);
	}

	private void RecvPropUpdateToServer(int peerID, string netID, string propName, byte[] propValueRaw, bool isUnreliable)
	{
		if (NetService.IsServer && !IsReplicatedPropertyValueSizeAllowed(propValueRaw?.Length ?? -1))
		{
			NetService.DisconnectPeer(peerID, "Property update exceeded the replication size limit.",
				DisconnectionCodeEnum.NetInstanceFailure);
			return;
		}
		if (!NetService.TryConsumeReplicatedStateIngress(peerID, transform: false, out bool startDisconnect))
		{
			if (startDisconnect) NetService.DisconnectPeer(peerID, "Property update rate limit exceeded.", DisconnectionCodeEnum.NetInstanceFailure);
			return;
		}
		if (string.IsNullOrEmpty(netID) || string.IsNullOrEmpty(propName) || propValueRaw == null) return;
		NetworkedObject? netObj = NetService.Root.GetNetObjectFromID(netID);

		if (netObj != null && !netObj.IsDeleted && netObj.ShouldReplicate)
		{
			PropSyncProp? entry = PropSyncRegistry.GetProp(netObj.GetType(), propName);

			if (entry == null) return;

			if (CheckPropHasAuthority(entry, netObj, peerID))
			{
				object? browserValue;
				try
				{
					browserValue = entry.Deserialize(propValueRaw);
				}
				catch (Exception ex)
				{
					PT.PrintErr("Rejected malformed property update ", propName, " on ", netObj.GetType().Name, ": ", ex);
					return;
				}
				if (!QueueBatchBroadcast(new() { NetID = netObj.NetworkedObjectID, PropName = propName,
					PropValueRaw = propValueRaw, IsUnreliable = isUnreliable, ExcludePeer = peerID, Sequence = -1 }, peerID)) return;
				netObj.RecvPropUpdateDecoded(entry, propValueRaw, browserValue);
				NetService.RecordHannabonBrowserProperty(netObj, propName, browserValue, peerID);
			}
		}
	}

	public static bool CheckPropHasAuthority(PropSyncProp prop, NetworkedObject netObj, int peerID) =>
		CheckPropHasAuthority(prop.HasSyncVar, prop.AllowAuthorWrite, prop.ServerOnly, netObj, peerID);

	private static bool CheckPropHasAuthority(bool hasSyncVar, bool allowAuthorWrite, bool serverOnly, NetworkedObject netObj, int peerID)
	{
		bool hasAuthority = false;

		if (hasSyncVar)
		{
			if (allowAuthorWrite && netObj.NetworkAuthority == peerID)
			{
				hasAuthority = true;
			}

			if (serverOnly && peerID != 1)
			{
				hasAuthority = false;
			}
		}
		else
		{
			hasAuthority = CheckAuthority(peerID, netObj.NetPropAuthority);
		}

		return hasAuthority;
	}

	private bool QueueBatchBroadcast(BatchBroadcastData broadcast, int sourcePeer = -1)
	{
		BatchBroadcastKey key = new(broadcast.NetID, broadcast.PropName, broadcast.IsUnreliable, broadcast.ExcludePeer);
		if (!_batchBroadcasts.ContainsKey(key) && _batchBroadcasts.Count >= MaxQueuedBatchBroadcasts)
		{
			if (sourcePeer > 1)
			{
				NetService.DisconnectPeer(sourcePeer, "Too many distinct property updates were sent at once.",
					DisconnectionCodeEnum.NetInstanceFailure);
				return false;
			}
			BroadcastBatchedProps();
		}
		_batchBroadcasts[key] = broadcast;
		return true;
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable, TransferChannel = 1)]
	private void NetRecvPropUpdateBatch(string netID, byte[] propDataRaw)
	{
		if (string.IsNullOrEmpty(netID)) return;
		if (_removedNetworkIDs.Contains(netID)) return;
		NetPropReplicateData[] propReplicates;
		try
		{
			propReplicates = propDataRaw is { Length: > 0 }
				? SerializeUtils.Deserialize<NetPropReplicateData[]>(propDataRaw) ?? []
				: [];
		}
		catch (Exception ex)
		{
			PT.PrintErr("Failed to deserialize prop batch for ", netID, ": ", ex);
			return;
		}
		NetworkedObject? netObj = NetService.Root.GetNetObj(netID);

		if (netObj != null)
		{
			foreach (NetPropReplicateData r in propReplicates)
			{
				if (string.IsNullOrEmpty(r.Name) || r.ValueRaw == null) continue;
				netObj.RecvPropUpdate(r.Name, r.ValueRaw, r.Sequence);
			}
		}
		else
		{
			// Queue the batch until netObj exists
			QueuePendingProps(netID, propReplicates.Where(r =>
				!string.IsNullOrEmpty(r.Name) && r.ValueRaw != null));
		}
	}

	private void QueuePendingProps(string netID, IEnumerable<NetPropReplicateData> updates)
	{
		// Only the server creates replicated objects. Unknown client-supplied IDs
		// cannot become authoritative server objects later.
		if (NetService.IsServer || NetService.IsDisconnected) return;
		if (NetService.NativeInstanceStreamingClient && NetService.IsPlaceReplicationDone) return;
		if (!_pendingProps.TryEnqueue(netID, updates))
			NetService.DisconnectSelf("Out-of-order replication exceeded its memory budget. Please rejoin.",
				DisconnectionCodeEnum.NetInstanceFailure);
	}

	/// Flush pending props
	public void FlushPendingProps(NetworkedObject netObj)
	{
		string netID = netObj.NetworkedObjectID;
		// Remove before invoking setters: callbacks may queue new work for this ID.
		if (_pendingProps.TryTake(netID, out List<NetPropReplicateData> queued))
		{
			foreach (NetPropReplicateData r in queued)
			{
				netObj.RecvPropUpdate(r.Name, r.ValueRaw, r.Sequence);
			}

		}
	}

	// Resolve objects that point to another object
	public void LookForResolvePending(NetworkedObject netObj)
	{
		// Several joints or values can wait for the same object. Resolve only that
		// target's bucket instead of rescanning every pending reference per spawn.
		IEnumerable<NetPropNetworkedObjectRef> ready = _pendingRefs.DetachTarget(netObj.NetworkedObjectID);
		foreach (NetPropNetworkedObjectRef nref in ready)
		{
			if (!_pendingRefs.Remove(nref, out NetworkedObject target)) continue;
			if (target.IsDeleted || nref.TargetProp == null) continue;
			try
			{
				target.ResolvePendingNetworkObjectRef(nref.TargetProp, netObj);
			}
			catch (Exception ex)
			{
				GD.PushError(nref.TargetProp, $" set failure (id {nref.NetID}) ", ex);
			}
		}
	}

	internal void AddPendingRef(NetPropNetworkedObjectRef reference, NetworkedObject source)
	{
		if (_pendingRefs.Add(reference, source)) return;
		if (reference.TargetProp is not null && !source.IsDeleted)
			source.ClearPendingNetworkObjectRef(reference.TargetProp);
		if (NetService.IsServer && !_pendingReferenceLimitWarningLogged)
		{
			_pendingReferenceLimitWarningLogged = true;
			PT.PrintWarn("Dropped unresolved object reference after the pending-reference budget was reached.");
		}
		else if (!NetService.IsServer)
			NetService.DisconnectSelf("Out-of-order object references exceeded the memory budget. Please rejoin.",
				DisconnectionCodeEnum.NetInstanceFailure);
	}

	internal void CancelPendingRef(NetworkedObject source, PropSyncProp property)
	{
		_pendingRefs.Cancel(source, property);
		_streamResolvedRefs?.Cancel(source,property);
	}

	internal void TrackNativeStreamReference(NetworkedObject source,PropSyncProp property,NetworkedObject target)
	{
		if (!NetService.NativeInstanceStreamingClient || target is RobloxTerrain
			|| target is not Instance instance || !instance.IsDescendantOf(NetService.Root.Environment)) return;
		(_streamResolvedRefs??=new(int.MaxValue)).Add(new() { NetID=target.NetworkedObjectID, TargetProp=property },source);
	}

	// Broadcast Batched Props to peers
	internal void BroadcastBatchedProps()
	{
		if (_batchBroadcasts.Count == 0) return;
		if (NetService.NetInstance is not { } network || !network.HasNativeRpcBroadcastRecipients())
		{
			_batchBroadcasts.Clear();
			return;
		}
		Dictionary<(int ExcludePeer, bool IsUnreliable), List<BatchBroadcastData>> groups = [];
		foreach (BatchBroadcastData broadcast in _batchBroadcasts.Values)
		{
			// Reparenting/deletion can happen after enqueueing and before this
			// tick. Never send a stale write into a now-private or retired object.
			NetworkedObject? current = NetService.Root.GetNetObjectFromID(broadcast.NetID);
			if (current == null || current.IsDeleted || !current.ShouldReplicate) continue;
			var key = (broadcast.ExcludePeer, broadcast.IsUnreliable);
			if (!groups.TryGetValue(key, out List<BatchBroadcastData>? group)) groups[key] = group = [];
			group.Add(broadcast);
		}
		foreach (var (key, group) in groups)
			BroadcastBatchPropExcludePeer(BuildPropPayload(group), key.IsUnreliable, key.ExcludePeer);

		_batchBroadcasts.Clear();
	}

	private void BroadcastBatchPropExcludePeer(BatchPropObjectData[] payload, bool unreliable, int excludePeer)
	{
		// Ignore if net instance is null (can be in creator)
		if (NetService.NetInstance == null) return;

		var rpcName = unreliable ? nameof(NetRecvBatchedPropsUnreliable) : nameof(NetRecvBatchedPropsReliable);
		byte[]? sharedPacket = null;
		byte[] SharedPacket() => sharedPacket ??= BuildRpcPacket(rpcName,SerializeUtils.Serialize(payload));
		TransferMode transferMode = unreliable ? TransferMode.Unreliable : TransferMode.Reliable;
		if (NetService.HasNativeInstanceStreams)
		{
			foreach (int peer in NetService.NetInstance.PeerIds)
			{
				if (peer==excludePeer || peer==NetService.LocalPeerID || NetService.IsHannabonBrowserPeer(peer)) continue;
				if (!NetService.HasNativeInstanceStream(peer)
					|| payload.All(item=>NetService.NativeInstanceVisible(peer,item.NetID)))
					NetService.NetInstance.SendMessage(peer,SharedPacket(),transferMode);
				else
				{
					var visible=payload.Where(item=>NetService.NativeInstanceVisible(peer,item.NetID)).ToArray();
					if (visible.Length!=0)
						NetService.NetInstance.SendMessage(peer,BuildRpcPacket(rpcName,SerializeUtils.Serialize(visible)),transferMode);
				}
			}
			return;
		}

		if (excludePeer == -1)
		{
			NetService.NetInstance.BroadcastMessage(SharedPacket(), transferMode);
		}
		else
		{
			NetService.NetInstance.BroadcastMessageExcept(SharedPacket(), transferMode, 0, excludePeer);
		}
	}

	// Groups flat broadcast list into per-NetID objects
	private static BatchPropObjectData[] BuildPropPayload(List<BatchBroadcastData> broadcasts)
	{
		Dictionary<string, List<BatchBroadcastData>> byNetworkID = [];
		foreach (BatchBroadcastData broadcast in broadcasts)
		{
			if (!byNetworkID.TryGetValue(broadcast.NetID, out List<BatchBroadcastData>? properties))
				byNetworkID[broadcast.NetID] = properties = [];
			properties.Add(broadcast);
		}
		BatchPropObjectData[] payload = new BatchPropObjectData[byNetworkID.Count];
		int index = 0;
		foreach (var (netID, properties) in byNetworkID)
		{
			BatchPropEntry[] entries = new BatchPropEntry[properties.Count];
			for (int i = 0; i < properties.Count; i++)
			{
				BatchBroadcastData property = properties[i];
				entries[i] = new BatchPropEntry
				{
					PropName = property.PropName,
					PropValueRaw = property.PropValueRaw,
					Sequence = property.Sequence
				};
			}
			payload[index++] = new BatchPropObjectData { NetID = netID, Props = entries };
		}
		return payload;
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvBatchedPropsReliable(byte[] propsRaw)
	{
		NetRecvBatchedProps(propsRaw);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Unreliable)]
	private void NetRecvBatchedPropsUnreliable(byte[] propsRaw)
	{
		NetRecvBatchedProps(propsRaw);
	}

	private void NetRecvBatchedProps(byte[] propsRaw)
	{
		BatchPropObjectData[]? objects;
		try
		{
			objects = propsRaw is { Length: > 0 }
				? SerializeUtils.Deserialize<BatchPropObjectData[]>(propsRaw)
				: [];
		}
		catch (Exception ex)
		{
			PT.PrintErr("Rejected malformed batched property update: ", ex);
			return;
		}
		if (objects == null) return;

		foreach (var obj in objects)
		{
			if (string.IsNullOrEmpty(obj.NetID) || obj.Props == null) continue;
			if (_removedNetworkIDs.Contains(obj.NetID)) continue;
			NetworkedObject? netObj = NetService.Root.GetNetObjectFromID(obj.NetID);

			if (netObj == null)
			{
				// Queue for later, with finite object and update budgets.
				QueuePendingProps(obj.NetID, obj.Props
					.Where(p => !string.IsNullOrEmpty(p.PropName) && p.PropValueRaw != null)
					.Select(p => new NetPropReplicateData
				{
					Name = p.PropName,
					ValueRaw = p.PropValueRaw,
					Sequence = p.Sequence
				}));
				continue;
			}

			foreach (var prop in obj.Props)
			{
				if (string.IsNullOrEmpty(prop.PropName) || prop.PropValueRaw == null) continue;
				netObj.RecvPropUpdate(prop.PropName, prop.PropValueRaw, prop.Sequence);
			}
		}
	}

	internal void ForgetNetworkObject(string networkID, NetworkedObject? netObj)
	{
		RetireNativeStreamReferences(networkID,netObj,restore:false);
		if (_removedNetworkIDs.Add(networkID))
		{
			_removedNetworkIDOrder.Enqueue(networkID);
			while (_removedNetworkIDOrder.Count > MaxRememberedRemovedNetworkIDs)
				_removedNetworkIDs.Remove(_removedNetworkIDOrder.Dequeue());
		}
		_pendingProps.Remove(networkID);
		IEnumerable<NetPropNetworkedObjectRef> retiring = _pendingRefs.CollectRetiring(networkID, netObj);
		foreach (NetPropNetworkedObjectRef reference in retiring)
		{
			if (!_pendingRefs.Remove(reference, out NetworkedObject source)) continue;
			if (reference.NetID == networkID
				&& reference.TargetProp != null
				&& !source.IsDeleted
				&& !ReferenceEquals(source, netObj))
			{
				source.ClearPendingNetworkObjectRef(reference.TargetProp);
			}
		}
	}

	internal bool IsRemovedNetworkObject(string networkID) => _removedNetworkIDs.Contains(networkID);

	internal void DropNativeStreamProps(string id,NetworkedObject source)
	{
		_pendingProps.Remove(id);
		_pendingRefs.DropSource(source);
		RetireNativeStreamReferences(id,source,restore:true);
	}

	private void RetireNativeStreamReferences(string id,NetworkedObject? source,bool restore)
	{
		if (_streamResolvedRefs is not { } resolved) return;
		if (source!=null) resolved.DropSource(source);
		foreach (var reference in resolved.DetachTarget(id))
		{
			if (!resolved.Remove(reference,out var owner)||owner.IsDeleted||owner.IsDetachedRuntimeObject
				|| reference.TargetProp is not { } property) continue;
			owner.ClearPendingNetworkObjectRef(property);
			if (restore) AddPendingRef(reference,owner);
		}
	}

	[MemoryPackable]
	private partial struct BatchPropObjectData
	{
		public string NetID;
		public BatchPropEntry[] Props;
	}

	[MemoryPackable]
	private partial struct BatchPropEntry
	{
		public string PropName;
		public byte[] PropValueRaw;
		public long Sequence;
	}

	private struct BatchBroadcastData
	{
		public string NetID;
		public string PropName;
		public byte[] PropValueRaw;
		public bool IsUnreliable;
		public int ExcludePeer;
		public long Sequence;
	}

	private readonly record struct BatchBroadcastKey(string NetID, string PropName, bool IsUnreliable, int ExcludePeer);
}
