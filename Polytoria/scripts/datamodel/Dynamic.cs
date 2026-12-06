// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
#if CREATOR
using Polytoria.Creator.UI;
using Polytoria.Creator.Spatial;
using Polytoria.Datamodel.Interfaces;
#endif
using Polytoria.Utils;
using Polytoria.Utils.DTOs;
using Polytoria.Compatibility.Roblox;
using Polytoria.Scripting.Datatypes;
using System;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Dynamic : Instance
{
	internal Node3D GDNode3D = null!;

	private Vector3 _nodeSize = Vector3.One; // NodeSize is global
	internal Vector3 NodeSize
	{
		get => _nodeSize;
		set
		{
			if (_nodeSize == value) return;
			_nodeSize = value;
			OnNodeSizeChanged(value);
		}
	}

	private const float MinScale = 0.001f;
	private const float LerpSpeed = 20;
	public event Action? TransformChanged;
	public event Action? ReliableTransformChanged;
	private List<Node3D>? _excludedBoundNodes;

	protected void ExcludeFromBounds(Node3D node) => (_excludedBoundNodes ??= []).Add(node);

	protected bool IsExcludedFromBounds(Node3D node)
	{
		if (_excludedBoundNodes is not { } excludedNodes) return false;
		foreach (Node3D excluded in excludedNodes)
			if (node == excluded || node.IsDescendantOf(excluded)) return true;
		return false;
	}
	private bool _hasSyncedOnce = false;
	private bool _locked;
	private bool _isFirstUpdate = true;
	private bool _isDirty = false;
	private static readonly HashSet<Dynamic> _pendingTransforms = [];
	private static bool _flushingTransformUpdates;
	private bool _pendingReliableTransform;

	private Transform3D _oldPartTransformApplied;
	private Transform3D _oldGlobalTransformApplied;
	private Transform3D _oldLocalTransformApplied;

	private int _netTransformAuthority = 1;

	protected virtual float PositionSyncThreshold => 0.5f;
	protected virtual float RotationSyncThreshold => 5f;

#if CREATOR
	private Area3D _boundArea3D = null!;
	private CollisionShape3D _boundCollider = null!;
	private BoxShape3D _boundShape = null!;
	internal bool HasBound => _boundArea3D != null;
	internal Aabb CreatorBounds;
	private readonly static Dictionary<Node, Dynamic> _creatorProxyToDyn = [];
#endif

	[Editable, ScriptProperty, NoSync, CloneIgnore, SaveIgnore]
	public Vector3 Position
	{
		get
		{
			return GetGlobalPosition();
		}
		set
		{
			SetGlobalPosition(value);
			if (AutoUpdateNetTransform)
			{
				UpdateNetTransformReliable();
			}
			OnPropertyChanged();
		}
	}

	[ScriptLegacyProperty("CFrame")]
	public RobloxCFrame RobloxCFrame
	{
		get
		{
			if (!GodotObject.IsInstanceValid(GDNode3D)) return new RobloxCFrame();
			if (!GDNode3D.IsInsideTree()) return RobloxCFrame.FromGodot(GetDetachedNodeTransform());
			VehicleWeldAssembly.Sync(this);
			return RobloxCFrame.FromGodot(GDNode3D.GlobalTransform);
		}
		set
		{
			// Roblox CFrame is an unscaled pose. Polytoria stores Size in
			// NodeSize; replacing the full native transform with a unit CFrame
			// would silently shrink every moved part to 1x1x1.
			Transform3D pose = value.ToGodot();
			SetGlobalTransform(new Transform3D(pose.Basis.ScaledLocalCompat(NodeSize), pose.Origin));
			if (AutoUpdateNetTransform) UpdateNetTransformReliable();
			OnPropertyChanged(nameof(Position));
		}
	}

	[ScriptLegacyProperty("CoordinateFrame")]
	public RobloxCFrame RobloxCoordinateFrame { get => RobloxCFrame; set => RobloxCFrame = value; }

	[ScriptLegacyProperty("Position")]
	public PTVector3 RobloxPosition
	{
		get => PTVector3.FromGDClass(RobloxCFrame.ToRoblox(GetGlobalPosition()));
		set => Position = RobloxCFrame.ToGodot(value.vector);
	}

	[Editable, ScriptProperty, NoSync, CloneIgnore, SaveIgnore]
	public Vector3 Rotation
	{
		get
		{
			Basis globalBasis = GetGlobalTransform().Basis;
			Quaternion q = globalBasis.GetRotationQuaternion();

			return MathUtils.Vector3RadToDeg(q.GetEuler());
		}
		set
		{
			Vector3 sanitizedValue = value.SanitizeNaN();
			if (GodotObject.IsInstanceValid(GDNode3D))
			{
				if (GDNode3D.IsInsideTree()) GDNode3D.GlobalRotationDegrees = sanitizedValue;
				else
				{
					Basis parentBasis = GetDetachedParentTransform().Basis.Orthonormalized();
					GDNode3D.Basis = (parentBasis.Inverse() * Basis.FromEuler(MathUtils.Vector3DegToRad(sanitizedValue))).Orthonormalized();
				}
			}
			ForceUpdateTransform();
			_oldGlobalTransformApplied = GetGlobalTransform();

			if (AutoUpdateNetTransform)
			{
				UpdateNetTransformReliable();
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, CloneIgnore, SaveIgnore]
	public Vector3 Size
	{
		get => GetGlobalTransform().Basis.Scale;
		set
		{
			Vector3 scale = new Vector3(
				Mathf.Max(value.X, MinScale),
				Mathf.Max(value.Y, MinScale),
				Mathf.Max(value.Z, MinScale)
			).SanitizeNaN(MinScale);

			var oldN = NodeSize;
			NodeSize = scale;
			PropagateParentSizeChanged(oldN);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, CloneIgnore, NoSync]
	public Vector3 LocalPosition
	{
		get
		{
			return GetLocalPosition();
		}
		set
		{
			SetLocalPosition(value);
			if (AutoUpdateNetTransform)
			{
				UpdateNetTransformReliable();
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, CloneIgnore, NoSync]
	public Vector3 LocalRotation
	{
		get
		{
			return GDNode3D.RotationDegrees;
		}
		set
		{
			GDNode3D.RotationDegrees = value.SanitizeNaN();
			if (AutoUpdateNetTransform)
			{
				UpdateNetTransformReliable();
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, CloneIgnore]
	public Vector3 LocalSize
	{
		get
		{
			return NodeSize / GetParentScale();
		}
		set
		{
			var oldN = NodeSize;
			ApplyLocalSize(value);
			PropagateParentSizeChanged(oldN);
			OnPropertyChanged();
		}
	}

	[ScriptProperty, CloneIgnore, NoSync]
	public Quaternion Quaternion
	{
		get => GetGlobalTransform().Basis.GetRotationQuaternion();
		set
		{
			Quaternion q = value;
			if (!q.IsFinite()) return;
			Transform3D pose = GetGlobalTransform();
			SetGlobalTransformRaw(new Transform3D(new Basis(q).ScaledLocalCompat(NodeSize), pose.Origin));
			if (AutoUpdateNetTransform)
			{
				UpdateNetTransformReliable();
			}
			OnPropertyChanged();
		}
	}

	[ScriptProperty, CloneIgnore, NoSync]
	public Quaternion LocalQuaternion
	{
		get => GetLocalTransform().Basis.GetRotationQuaternion();
		set
		{
			Quaternion q = value;
			if (!q.IsFinite()) return;
			GDNode3D.Basis = new(q);
			if (AutoUpdateNetTransform)
			{
				UpdateNetTransformReliable();
			}
			OnPropertyChanged();
		}
	}

	[Editable(IsHidden = true), ScriptProperty, DefaultValue(false)]
	public bool Locked
	{
		get => _locked;
		set
		{
			if (_locked == value)
			{
				return;
			}

			_locked = value;

#if CREATOR
			Explorer.RefreshLocked(this);
#endif
			OnPropertyChanged();
		}
	}

	[SyncVar(AllowAuthorWrite = false, ServerOnly = true)]
	public int NetTransformAuthority
	{
		get => _netTransformAuthority;
		set
		{
			_netTransformAuthority = value;
			if (this is Physical physical && GDNode3D != null && GodotObject.IsInstanceValid(GDNode3D))
				physical.UpdateFreeze();
			OnPropertyChanged();
		}
	}

	// correct for godot would be -Z, but due to issues described in issue #369, we are using +Z except for the camera
	[ScriptProperty(NativeOnly = true)] public Vector3 Forward => GetGlobalTransform().Basis.Z.Normalized();
	[ScriptProperty(NativeOnly = true)] public Vector3 Right => GetGlobalTransform().Basis.X.Normalized();
	[ScriptProperty(NativeOnly = true)] public Vector3 Up => GetGlobalTransform().Basis.Y.Normalized();

	public override Node CreateGDNode()
	{
		return new Node3D();
	}

	public override void InitGDNode()
	{
		GDNode3D = (Node3D)GDNode;
		base.InitGDNode();
	}

	public override void PreDelete()
	{
		_pendingTransforms.Remove(this);
		_pendingReliableTransform = false;
		_excludedBoundNodes?.Clear();
#if CREATOR
		if (_boundArea3D != null)
		{
			_creatorProxyToDyn.Remove(_boundArea3D);
			if (Node.IsInstanceValid(_boundArea3D))
			{
				_boundArea3D.QueueFree();
				_boundArea3D.Dispose();
			}
		}
#endif
		base.PreDelete();
	}

	public override void Init()
	{
#if CREATOR
		CreateCreatorBounds();
#endif
		SetPhysicsProcessWAuthor(false);
		base.Init();
	}

	/// <summary>
	/// Set physics process state, will check first if has authority, if currently hold an authority. Physics process will always be true
	/// This is to still allow position sync from network transform owner without server interfering physics process state
	/// </summary>
	/// <param name="to"></param>
	private void SetPhysicsProcessWAuthor(bool to)
	{
		if (Root != null && Root.Network != null)
			if (NetTransformAuthority == Root.Network.LocalPeerID)
			{
				SetPhysicsProcess(true);
				return;
			}
		SetPhysicsProcess(to);
	}

	public override void Ready()
	{
		if (Root != null && Root.Network != null && Root.Network.IsServer)
		{
			UpdateNetTransformReliable();
		}
		base.Ready();
	}

	private Transform3D? _lastSentTransform;
	private Transform3D _netTransform;
	private Transform3D _currentTransform;
	private bool _lerpUnreliable = false;

	private Transform3D _lastNotifiedTransform;
	private bool _hasNotifiedOnce;

	/// <summary>
	/// Set if netwwork transform will be update automatically once setter called
	/// set this to false if you update them manually every frame via UpdateNetTransform()
	/// </summary>
	public bool AutoUpdateNetTransform { get; internal set; } = true;
	private bool _overrideNetworkTransform = false;

	/// <summary>
	/// Set to true if transform will be overrided, essentially ignoring network transform
	/// </summary>
	public bool OverrideNetworkTransform
	{
		get => _overrideNetworkTransform;
		internal set
		{
			if (value && !_overrideNetworkTransform)
			{
				_isDirty = false;
				_lerpUnreliable = false;
			}
			_overrideNetworkTransform = value;
		}
	}

	/// <summary>
	/// Virtual function to notify when node size changed
	/// </summary>
	/// <param name="newSize"></param>
	internal virtual void OnNodeSizeChanged(Vector3 newSize) { }

	public void UpdateTransformTick(double delta)
	{
		if (!_lerpUnreliable) { return; }

		Transform3D old = _currentTransform;

		UpdateTransform(delta);

		if (_currentTransform != old)
		{
			InvokeTransformChanged(old);
		}
		if (!_isDirty && this is not NPC { IsSitting: true })
		{
			SetPhysicsProcessWAuthor(false);
		}
	}

	private void UpdateTransform(double delta)
	{
		if (!_isDirty) return;
		// If has transform authority, no need to update yourself
		if (NetTransformAuthority == Root.Network.LocalPeerID) return;

		float positionDistance = _currentTransform.Origin.DistanceTo(_netTransform.Origin);

		// Check if this is the first update or if distance is too large
		if (_isFirstUpdate || positionDistance > 8f)
		{
			// Snap directly to target
			_currentTransform = _netTransform;
			_isFirstUpdate = false;
			_isDirty = false;
			SetLocalTransform(_currentTransform);
		}
		else
		{
			Vector3 newPosition = _currentTransform.Origin.Lerp(_netTransform.Origin, MathUtils.ExpDecay((float)delta, LerpSpeed));
			Vector3 newScale = _netTransform.Basis.Scale;
			Quaternion targetRotation = _netTransform.Basis.Orthonormalized().GetRotationQuaternion();
			Quaternion currentRotation = (this is Part)
				? GDNode3D.Transform.Basis.Orthonormalized().GetRotationQuaternion()
				: _currentTransform.Basis.Orthonormalized().GetRotationQuaternion();

			Quaternion smoothRot = currentRotation.Slerp(targetRotation, MathUtils.ExpDecay((float)delta, LerpSpeed));

			// Dimensions belong to the object's local axes, including during rotation.
			_currentTransform = new Transform3D(new Basis(smoothRot).ScaledLocalCompat(newScale), newPosition);
			if (positionDistance < 0.01f && currentRotation.AngleTo(targetRotation) < 0.01f)
			{
				_isDirty = false;
				_currentTransform = _netTransform;
			}

			if (this is Part)
			{
				// Apply the selected pose, including the exact target on the final tick.
				// Using the earlier interpolation values leaves a permanent residual.
				Transform3D setto = new(_currentTransform.Basis.Orthonormalized(), _currentTransform.Origin);
				// Only update when changed
				if (!_oldPartTransformApplied.IsEqualApprox(setto))
				{
					_oldPartTransformApplied = setto;

					// Update raw without scale, scale is already handled via reliable update
					GDNode3D.Transform = setto;
				}
			}
			else
			{
				// Update all on non parts, scale data might be carried over
				SetLocalTransformRaw(_currentTransform);
			}
		}
	}

	[ScriptMethod]
	public void LookAt(object target)
	{
		LookAt(target, Vector3.Up);
	}

	[ScriptMethod]
	public void LookAt(object target, Vector3 up)
	{
		Vector3 pos;
		if (target is Vector3 targetPos)
		{
			pos = targetPos;
		}
		else if (target is Dynamic dyn)
		{
			pos = dyn.Position;
		}
		else
		{
			throw new InvalidOperationException("LookAt Target is invalid");
		}
		if (!GodotObject.IsInstanceValid(GDNode3D)) return;

		Vector3 lookTarget = pos;
		Vector3 origin = GetGlobalPosition();

		// Godot's LookAt points at -Z, Polytoria uses +Z as forward
		if (this is not Camera)
		{
			lookTarget = origin - (pos - origin);
		}

		Vector3 direction = lookTarget - origin;
		if (!direction.IsFinite() || direction.LengthSquared() < 0.000001f) return;
		direction = direction.Normalized();
		if (!up.IsFinite() || up.LengthSquared() < 0.000001f) up = Vector3.Up;
		else up = up.Normalized();
		if (Mathf.Abs(direction.Dot(up)) > 0.999f)
			up = MathF.Abs(direction.Dot(Vector3.Up)) < 0.9f ? Vector3.Up : Vector3.Right;
		lookTarget = origin + direction;

		if (GDNode3D.IsInsideTree()) GDNode3D.LookAt(lookTarget, up);
		else
		{
			Basis lookBasis = Basis.LookingAt(direction, up);
			SetGlobalTransformRaw(new Transform3D(lookBasis.ScaledLocalCompat(NodeSize), origin));
		}

		UpdateNetTransformReliable();
	}

	[ScriptMethod]
	public void Translate(Vector3 translation)
	{
		SetGlobalTransform(GetGlobalTransform().Translated(translation));
		if (AutoUpdateNetTransform)
		{
			UpdateNetTransformReliable();
		}
	}

	[ScriptMethod]
	public void RotateAround(Vector3 point, Vector3 axis, float angle)
	{
		Transform3D transform = GetGlobalTransform();

		transform.Origin -= point;

		Basis rotation = new(axis.Normalized(), Mathf.DegToRad(angle));

		transform.Basis = rotation * transform.Basis;
		transform.Origin = rotation.Xform(transform.Origin);

		transform.Origin += point;

		SetGlobalTransform(transform);

		if (AutoUpdateNetTransform)
		{
			UpdateNetTransformReliable();
		}
	}

	[ScriptMethod]
	public void Rotate(Vector3 eulerAngles)
	{
		Vector3 radians = eulerAngles * Mathf.DegToRad(1.0f);

		GDNode3D.RotateObjectLocal(Vector3.Right, radians.X);
		GDNode3D.RotateObjectLocal(Vector3.Up, radians.Y);
		GDNode3D.RotateObjectLocal(Vector3.Back, radians.Z);

		if (AutoUpdateNetTransform)
		{
			UpdateNetTransformReliable();
		}
	}

	// NOTE: Update operations needs transform to be force updated as godot does not update them instantly
	protected void UpdateNetTransform()
	{
		if (Root == null || Root.Network == null) return;
		if (IsDeleted || !GodotObject.IsInstanceValid(GDNode3D) || GDNode3D.IsQueuedForDeletion()) return;

		GDNode3D.ForceUpdateTransform();
		Transform3D current = GetLocalTransform();

		// Browser physics must observe the first resolved motion, including a
		// slow ball leaving rest. The native peer deadband below (half a stud /
		// five degrees) can hide that motion for a second. Publish the current
		// authoritative pose independently of that native transport deadband.
		if (Root.IsLoaded && Root.Network.IsServer && this is Physical { Anchored: false })
			Root.Network.RecordHannabonBrowserPhysicsTransform(this);

		if (_lastSentTransform is Transform3D lastSent)
		{
			if (!HasChangedForNetworkSync(lastSent, current))
			{
				return;
			}
		}

		_lastSentTransform = current;

		UpdateCurrentTransformCache(current);
		if (!Root.IsLoaded) return;
		SendNetTransformUnreliable(current);
	}

	protected void UpdateNetTransformReliable()
	{
		QueueTransformUpdate(true);
	}

	internal void QueueTransformUpdate(bool reliable = false)
	{
		if (IsDeleted || !GodotObject.IsInstanceValid(GDNode3D) || GDNode3D.IsQueuedForDeletion()) return;
		// Pose reads and physics queries stay immediate. Coalesce only the
		// expensive notification traversal and transport work until a frame or
		// reliable-event fence, never across that fence.
		ForceUpdateTransform();
		_pendingReliableTransform |= reliable;
		_pendingTransforms.Add(this);
	}

	internal static void FlushTransformUpdates(World? world = null)
	{
		if (_flushingTransformUpdates || _pendingTransforms.Count == 0) return;
		_flushingTransformUpdates = true;
		try
		{
			Dynamic[] pending = [.. _pendingTransforms];
			foreach (Dynamic target in pending)
			{
				if (world != null && !ReferenceEquals(target.Root, world)) continue;
				_pendingTransforms.Remove(target);
				try { target.CommitTransformUpdate(); }
				catch (Exception exception) { GD.PushError(exception); }
			}
		}
		finally { _flushingTransformUpdates = false; }
	}

	private void CommitTransformUpdate()
	{
		bool reliable = _pendingReliableTransform;
		_pendingReliableTransform = false;
		if (Root == null || Root.Network == null) return;
		if (IsDeleted || !GodotObject.IsInstanceValid(GDNode3D) || GDNode3D.IsQueuedForDeletion()) return;

		ForceUpdateTransform();
		Transform3D current = GetLocalTransform();

		UpdateCurrentTransformCache(current);
		if (IsDeleted || !GodotObject.IsInstanceValid(GDNode3D) || !GetLocalTransform().IsEqualApprox(current)) return;
		if (!reliable || _lastSentTransform?.IsEqualApprox(current) == true) return;
		_lastSentTransform = current;
		if (!Root.IsLoaded) return;
		SendNetTransformReliable(current);
	}

	protected void SendNetTransformUnreliable(bool lerp = true)
	{
		if (Root == null || Root?.Network == null) { return; }

		ForceUpdateTransform();
		Transform3D current = GetLocalTransform();
		UpdateCurrentTransformCache(current);
		SendNetTransformUnreliable(current, lerp);
	}

	private void SendNetTransformUnreliable(Transform3D current, bool lerp = true)
	{
		TransformPayloadDto payload = TransformPayloadDto.FromGDTransform(current);

		if (!Root.Network.IsServer)
		{
			// Send transform to server
			Root.Network.TransformSync.SendTransformToServer(this, payload, lerp);
		}
		else
		{
			// Server broadcasts to all clients
			Root.Network.TransformSync.BroadcastTransformFromServer(this, payload, lerp, reliable: false);
		}
	}

	protected void SendNetTransformReliable(bool lerp = false)
	{
		if (Root == null || Root?.Network == null) return;
		_lerpUnreliable = false;

		ForceUpdateTransform();
		Transform3D current = GetLocalTransform();
		UpdateCurrentTransformCache(current);
		SendNetTransformReliable(current, lerp);
	}

	private void SendNetTransformReliable(Transform3D current, bool lerp = false)
	{
		ReliableTransformChanged?.Invoke();

		if (Root.Network.IsServer)
		{
			TransformPayloadDto payload = TransformPayloadDto.FromGDTransform(current);
			Root.Network.TransformSync.BroadcastTransformFromServer(this, payload, lerp, reliable: true);
		}

		// Cannot broadcast as reliable in client, values are ignored in client
	}

	/// <summary>
	/// Must be called after manual transform update
	/// </summary>
	internal void UpdateCurrentTransformCache()
	{
		if (!GDNode3D.IsInsideTree()) return;
		ForceUpdateTransform();
		UpdateCurrentTransformCache(GetLocalTransform());
	}

	private void UpdateCurrentTransformCache(Transform3D newt)
	{
		Transform3D previous = _currentTransform;
		_currentTransform = newt;
		if (newt != previous)
		{
			if (_hasSyncedOnce)
			{
				InvokeTransformChanged(previous);
			}
			else
			{
				_hasSyncedOnce = true;
			}
		}
	}

	/// <summary>
	/// Function for processing transform, can be used for sanity checks
	/// </summary>
	/// <param name="fromPeer"></param>
	/// <param name="newTransform"></param>
	/// <returns></returns>
	internal virtual TransformPayloadDto TransformNetworkPass(int fromPeer, TransformPayloadDto newTransform)
	{
		return newTransform;
	}

	internal virtual bool TransformNetworkCheck(TransformPayloadDto newTransform)
	{
		return true;
	}

	internal void UpdateTransformFromNet(TransformPayloadDto transform, bool isReliable, bool lerpTransform)
	{
		if (OverrideNetworkTransform) return;
		Transform3D previous = _currentTransform;
		Vector3 scale = GetLocalTransform().Basis.Scale;
		_netTransform = new Transform3D(
			new Basis(transform.Rotation).ScaledLocalCompat(scale),
			transform.Position
		);
		_isDirty = true;

		// TODO: SetPhysicsProcess affects Physical.cs's tick, but could also affect other behaviour.
		// Maybe we need to make something dedicated to physical tick?

		// temporary set to disable lerping on non player
		// object seems to glitch weirdly when lerping
		// TODO: come back and fix this
		if (Root.Network.IsServer || !lerpTransform)
		{
			_lerpUnreliable = false;
			SetPhysicsProcessWAuthor(false);

			_currentTransform = _netTransform;
			SetLocalTransform(_netTransform);
		}
		else if (lerpTransform && !Root.Network.IsServer)
		{
			_lerpUnreliable = true;
			SetPhysicsProcessWAuthor(true);
		}

		if (isReliable)
		{
			ReliableTransformChanged?.Invoke();
		}

		InvokeTransformChanged(previous);
	}

#if CREATOR
	private void CreateCreatorBounds()
	{
		if (Root == null) return;
		if (Root.SessionType != World.SessionTypeEnum.Creator) return;

		_boundArea3D = new()
		{
			Monitorable = true,
			Monitoring = false,
		};
		SetCreatorBoundActive(true);
		_creatorProxyToDyn[_boundArea3D] = this;

		_boundShape = new();

		_boundCollider = new()
		{
			Shape = _boundShape
		};

		_boundArea3D.AddChild(_boundCollider);
		Root.Environment.GDNode.AddChild(_boundArea3D, @internal: Node.InternalMode.Back);

		UpdateCreatorBounds();
	}

	internal void UpdateCreatorBounds()
	{
		if (_boundShape == null) return;
		if (Root == null) return;
		if (Root.SessionType != World.SessionTypeEnum.Creator) return;

		Aabb bound = CalculateBounds();

		CreatorBounds = bound;

		_boundShape.Size = bound.Size;
		_boundCollider.Position = bound.GetCenter();
	}

	public static Dynamic? GetDynFromCreatorBounds(Node collider)
	{
		if (_creatorProxyToDyn.TryGetValue(collider, out Dynamic? dyn)) return dyn;
		return null;
	}

	internal Rid GetBoundRid()
	{
		return _boundArea3D.GetRid();
	}

	internal void RefreshCreatorBound()
	{
		UpdateCreatorBounds();
		SetCreatorBoundActive(!IsHidden);
	}

	private void SetCreatorBoundActive(bool to)
	{
		if (_boundArea3D == null) return;
		_boundArea3D.CollisionLayer =
			to && this is not IGroup and not Camera and not Physical
				? 1 << 2
				: 0u;
	}

	internal void PropagateUpdateCreatorBounds()
	{
		foreach (Instance item in GetChildren())
		{
			if (item is Dynamic dyn)
			{
				dyn.PropagateUpdateCreatorBounds();
				dyn.UpdateCreatorBounds();
			}
		}
		UpdateCreatorBounds();
	}
#endif

	internal void InvokeTransformChanged(Transform3D? previous = null)
	{
#if CREATOR
		if (Root.CreatorContext != null && Root.CreatorContext.Gizmos != null)
		{
			if (!Root.CreatorContext.Gizmos.HoveringGizmos && !Root.CreatorContext.Gizmos.IsDraggingDynamic)
			{
				// Update creator bounds if not changed by gizmos
				UpdateCreatorBounds();
			}
		}
#endif

		bool moved = true;
		bool rotated = true;
		bool resized = true;

		Transform3D current = GetLocalTransform();

		if (previous != null && _hasNotifiedOnce)
		{
			bool sameBasis = _lastNotifiedTransform.Basis == current.Basis;
			moved = _lastNotifiedTransform.Origin.DistanceTo(current.Origin) > 0.001f;
			rotated = !sameBasis && _lastNotifiedTransform.Basis.GetRotationQuaternion().AngleTo(current.Basis.GetRotationQuaternion()) > 0.001f;
			resized = !sameBasis && (_lastNotifiedTransform.Basis.Scale - current.Basis.Scale).Length() > 0.001f;
		}

		// Notify transform change without sync to clients
		if (moved)
		{
			OnPropertyChanged(nameof(Position), false);
			OnPropertyChanged(nameof(LocalPosition), false);
		}
		if (rotated)
		{
			OnPropertyChanged(nameof(Rotation), false);
			OnPropertyChanged(nameof(LocalRotation), false);
			OnPropertyChanged(nameof(Quaternion), false);
			OnPropertyChanged(nameof(LocalQuaternion), false);
		}
		if (resized)
		{
			OnPropertyChanged(nameof(Size), false);
			OnPropertyChanged(nameof(LocalSize), false);
		}

		if (moved || rotated || resized)
		{
			_lastNotifiedTransform = current;
			_hasNotifiedOnce = true;
		}

		TransformChanged?.Invoke();
		foreach (Instance item in Children.Count == 0 ? Array.Empty<Instance>() : GetChildren())
		{
			if (item is Dynamic dyn)
			{
				dyn.InvokeTransformChanged();
			}
		}

		// Destroy entity/rigidbodies under part destroy height
		// Players have their own kill/respawn cutoff. Deleting their controller
		// here bypasses that lifecycle and throws from the protected-player gate.
		if (Root != null && Root.Environment != null && this is Physical physical && this is not Player)
		{
			if (Position.Y <= Root.Environment.PartDestroyHeight && !physical.Anchored)
			{
				// If not client, ignore PartDestroyHeight rule
				if (Root.SessionType != World.SessionTypeEnum.Client) return;

				// If network is not ready, return
				if (!IsNetworkReady) return;

				Delete();
			}
		}
	}

	internal void PropagateParentSizeChanged(Vector3 oldParentSize)
	{
		foreach (Instance item in GetChildren())
		{
			if (item is Dynamic dyn)
			{
				var oldDynSize = dyn.NodeSize;
				Vector3 cachedLocalSize = dyn.NodeSize / oldParentSize;

				dyn.ApplyLocalSize(cachedLocalSize);

				// Apply position
				Vector3 sizeRatio = NodeSize / oldParentSize;
				dyn.GDNode3D.Position *= sizeRatio;

				dyn.NotifySizeChange();
				dyn.PropagateParentSizeChanged(oldDynSize);
			}
		}
	}

	internal void ApplyLocalSize(Vector3 localSize)
	{
		Vector3 scale = new Vector3(
			Mathf.Max(localSize.X, MinScale),
			Mathf.Max(localSize.Y, MinScale),
			Mathf.Max(localSize.Z, MinScale)
		).SanitizeNaN(MinScale);

		Vector3 parentScale = GetParentScale();
		NodeSize = scale * parentScale;
	}

	internal void NotifySizeChange()
	{
		OnPropertyChanged(nameof(LocalSize), false);
		OnPropertyChanged(nameof(Size), false);
	}

	public override void HiddenChanged(bool to)
	{
		// Player cannot be hidden
		if (this is Player) return;
		// Logical objects can outlive their streamed or retired scene node.
		// Deferred visibility notifications must not write through that old lease.
		if (IsDeleted || !GodotObject.IsInstanceValid(GDNode3D) || GDNode3D.IsQueuedForDeletion()) return;

		GDNode3D.Visible = !to;

#if CREATOR
		if (_boundArea3D != null)
		{
			_boundArea3D.Monitorable = !to;
			RefreshCreatorBound();
		}
#endif

		base.HiddenChanged(to);
	}

	internal Vector3 GetGlobalPosition()
	{
		if (!GodotObject.IsInstanceValid(GDNode3D)) return Vector3.Zero;
		if (!GDNode3D.IsInsideTree()) return GetDetachedNodeTransform().Origin;
		VehicleWeldAssembly.Sync(this);
		return GDNode3D.GlobalPosition;
	}

	internal void SetGlobalPosition(Vector3 to)
	{
		if (!to.IsFinite()) return;
		if (!GodotObject.IsInstanceValid(GDNode3D)) return;
		if (!GDNode3D.IsInsideTree())
		{
			Transform3D parent = GetDetachedParentTransform();
			if (Mathf.Abs(parent.Basis.Determinant()) < 0.000001f) return;
			GDNode3D.Position = parent.AffineInverse() * to;
			return;
		}
		VehicleWeldAssembly.Sync(this);
		if (VehicleWeldAssembly.ApplyPose(this, new Transform3D(GDNode3D.GlobalBasis, to))) return;
		GDNode3D.GlobalPosition = to;
		ForceUpdateTransform();
	}

	internal Vector3 GetLocalPosition()
	{
		if (!GodotObject.IsInstanceValid(GDNode3D)) return Vector3.Zero;
		return GetLocalTransform().Origin / GetParentScale();
	}

	internal void SetLocalPosition(Vector3 to)
	{
		if (!to.IsFinite() || !GodotObject.IsInstanceValid(GDNode3D)) return;
		var t = GetLocalTransform();
		SetLocalTransform(new Transform3D(t.Basis, to * GetParentScale()));
	}

	internal Transform3D GetGlobalTransform()
	{
		if (!GodotObject.IsInstanceValid(GDNode3D)) return Transform3D.Identity;
		// GlobalTransform logs a Godot error and returns identity for nodes that
		// have not entered the scene tree yet. These nodes are common while a
		// model is being assembled; compose their local Node3D chain directly.
		if (!GDNode3D.IsInsideTree())
			return GetDetachedNodeTransform() * Transform3D.Identity.Scaled(NodeSize);

		VehicleWeldAssembly.Sync(this);
		var t = GDNode3D.GlobalTransform;
		return t * Transform3D.Identity.Scaled(NodeSize);
	}

	private Transform3D GetDetachedNodeTransform()
	{
		Transform3D transform = Transform3D.Identity;
		Node? current = GDNode3D;
		while (current is Node3D node && GodotObject.IsInstanceValid(node))
		{
			transform = node.Transform * transform;
			current = node.GetParent();
		}
		return transform;
	}

	private Transform3D GetDetachedParentTransform()
	{
		Transform3D transform = Transform3D.Identity;
		Node? current = GDNode3D.GetParent();
		while (current is Node3D node && GodotObject.IsInstanceValid(node))
		{
			transform = node.Transform * transform;
			current = node.GetParent();
		}
		return transform;
	}

	internal Transform3D GetLocalTransform()
	{
		if (!GodotObject.IsInstanceValid(GDNode3D)) return Transform3D.Identity;
		var t = GDNode3D.Transform;
		return t * Transform3D.Identity.Scaled(NodeSize / GetParentScale());
	}

	internal void SetGlobalTransformRaw(Transform3D to)
	{
		if (!GodotObject.IsInstanceValid(GDNode3D)) return;
		if (!to.Origin.IsFinite() || !to.Basis.X.IsFinite() || !to.Basis.Y.IsFinite() || !to.Basis.Z.IsFinite()) return;
		Transform3D detachedParent = Transform3D.Identity;
		if (!GDNode3D.IsInsideTree())
		{
			detachedParent = GetDetachedParentTransform();
			if (Mathf.Abs(detachedParent.Basis.Determinant()) < 0.000001f) return;
		}
		if (_oldGlobalTransformApplied == to && GetGlobalTransform().IsEqualApprox(to)) return;
		_oldGlobalTransformApplied = to;

		Vector3 scale = new Vector3(
			to.Basis.Column0.Length(),
			to.Basis.Column1.Length(),
			to.Basis.Column2.Length()
		).SanitizeNaN();

		var oldN = NodeSize;
		NodeSize = scale;

		Transform3D pose = new(to.Basis.Orthonormalized(), to.Origin.SanitizeNaN());
		if (GDNode3D.IsInsideTree())
		{
			if (!VehicleWeldAssembly.ApplyPose(this, pose)) GDNode3D.GlobalTransform = pose;
		}
		else
		{
			GDNode3D.Transform = detachedParent.AffineInverse() * pose;
		}
		PropagateParentSizeChanged(oldN);
	}

	internal void SetLocalTransformRaw(Transform3D to)
	{
		if (!GodotObject.IsInstanceValid(GDNode3D)) return;
		if (!to.Origin.IsFinite() || !to.Basis.X.IsFinite() || !to.Basis.Y.IsFinite() || !to.Basis.Z.IsFinite()) return;
		if (_oldLocalTransformApplied == to && GetLocalTransform().IsEqualApprox(to)) return;
		_oldLocalTransformApplied = to;

		Vector3 scale = new Vector3(
			to.Basis.Column0.Length(),
			to.Basis.Column1.Length(),
			to.Basis.Column2.Length()
		).SanitizeNaN();

		var oldN = NodeSize;
		NodeSize = scale * GetParentScale();
		GDNode3D.Transform = new(to.Basis.Orthonormalized(), to.Origin.SanitizeNaN());
		if (!oldN.IsEqualApprox(NodeSize))
		{
			PropagateParentSizeChanged(oldN);
		}
	}

	private Vector3 GetParentScale()
	{
		if (Parent is Dynamic p)
			return p.NodeSize;
		return Vector3.One;
	}

	internal void SetGlobalTransform(Transform3D to)
	{
		SetGlobalTransformRaw(to);
		QueueTransformUpdate();
	}

	internal void SetLocalTransform(Transform3D to)
	{
		SetLocalTransformRaw(to);
		QueueTransformUpdate();
	}

	internal void ForceUpdateTransform()
	{
		if (!GodotObject.IsInstanceValid(GDNode3D) || !GDNode3D.IsInsideTree()) return;
		GDNode3D.ForceUpdateTransform();
	}

	internal void CopyTransformTo(Dynamic target, bool asGlobal = false)
	{
		if (!GodotObject.IsInstanceValid(GDNode3D) || !GodotObject.IsInstanceValid(target.GDNode3D)) return;
		target.NodeSize = NodeSize;

		if (asGlobal)
		{
			Transform3D global = GDNode3D.IsInsideTree() ? GDNode3D.GlobalTransform : GetDetachedNodeTransform();
			if (target.GDNode3D.IsInsideTree()) target.GDNode3D.GlobalTransform = global;
			else
			{
				Transform3D parent = target.GetDetachedParentTransform();
				if (Mathf.Abs(parent.Basis.Determinant()) < 0.000001f) return;
				target.GDNode3D.Transform = parent.AffineInverse() * global;
			}
		}
		else
		{
			target.GDNode3D.Transform = GDNode3D.Transform;
		}

		target.UpdateCurrentTransformCache();
	}

	protected bool HasChangedForNetworkSync(Transform3D a, Transform3D b)
	{
		float dst = a.Origin.DistanceTo(b.Origin);
		if (dst > PositionSyncThreshold)
		{
			return true;
		}

		Quaternion aRot = a.Basis.GetRotationQuaternion().Normalized();
		Quaternion bRot = b.Basis.GetRotationQuaternion().Normalized();

		float deg = Mathf.RadToDeg(aRot.AngleTo(bRot));
		if (deg > RotationSyncThreshold)
		{
			return true;
		}

		return false;
	}

	/// <summary>
	/// GetBounds for scripting uses, for internal use. use CalculateBounds
	/// </summary>
	/// <returns></returns>
	[ScriptMethod]
	public Aabb GetBounds()
	{
		return CalculateBounds();
	}

	internal void SetVisualMaskLayer(int layer, bool to)
	{
		foreach (Node item in GetDescendantsInternal(GDNode))
		{
			if (item is VisualInstance3D v)
			{
				v.SetLayerMaskValue(layer, to);
			}
		}
	}

	internal Aabb CalculateBounds()
	{
		Aabb? bounds = null;

		Instance[] all = [this, .. GetDescendants()];

		foreach (Instance item in all)
		{
			if (item is Part part)
			{
				Aabb pBounds = part.GetSelfBound();

				if (bounds == null)
				{
					bounds = pBounds;
				}
				else
				{
					bounds = bounds.Value.Merge(pBounds);
				}
			}
			else if (item is Light l)
			{
				Transform3D t = l.GetGlobalTransform();

				Aabb pBounds = new(t.Origin - Vector3.One, Vector3.One * 2);

				if (bounds == null)
				{
					bounds = pBounds;
				}
				else
				{
					bounds = bounds.Value.Merge(pBounds);
				}
			}
			else if (item is Dynamic dyn)
			{
				Node[] scanNodes = [GDNode3D, .. GetNonInstanceDescendants(dyn.GDNode3D)];

				foreach (Node n in scanNodes)
				{
#if CREATOR
					if (n is ISpatial) continue;
#endif
					if (n is VisualInstance3D v3d)
					{
						if (!v3d.IsVisibleInTree())
						{
							continue;
						}

						if (IsExcludedFromBounds(v3d))
						{
							continue;
						}

						if (!v3d.IsInsideTree())
						{
							continue;
						}

						Aabb vBounds = v3d.GlobalTransform * v3d.GetAabb();
						if (vBounds.Size == Vector3.Zero)
						{
							continue;
						}

						if (bounds == null)
						{
							bounds = vBounds;
						}
						else
						{
							bounds = bounds.Value.Merge(vBounds);
						}
					}
				}
			}
		}

		return bounds ?? new(GetGlobalPosition(), Vector3.One * 0.5f);
	}

	public virtual Aabb GetSelfBound() { return default; }
}
