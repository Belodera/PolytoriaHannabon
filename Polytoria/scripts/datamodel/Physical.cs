// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Datamodel.Data;
using Polytoria.Networking;
using Polytoria.Networking.RateLimiters;
using Polytoria.Scripting;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Polytoria.Datamodel;

[Abstract]
public partial class Physical : Dynamic
{
	public const float MinMass = 0.01f;
	private static readonly Dictionary<CollisionObject3D, Physical> _bodyToPhysical = [];
	private static readonly Dictionary<Node, Physical> _proxyToPhysical = [];
	private static readonly ConditionalWeakTable<CollisionShape3D, RemoteLinkConfig> _remoteLinkConfigs = [];
	private static readonly ConditionalWeakTable<CollisionShape3D, TrackedNodesState> _trackedNodes = [];

	private sealed class RemoteLinkConfig
	{
		public Node? Target;
		public Vector3 Offset = Vector3.Zero;
		public bool HasOffset;
		public Transform3D? LocalPose;
	}

	private sealed class TrackedNodesState
	{
		public List<Node> TouchAreaNodes { get; } = [];
		public List<Node> CollisionSyncNodes { get; } = [];
	}

	private const float TouchedGapCheck = 20f;
	private bool _anchored = true;
	private bool _canCollide = true;
	private uint _collisionLayers = 1, _collisionMask = 1;
	private Vector3 _velocity = Vector3.Zero;
	private Vector3 _angularVelocity = Vector3.Zero;
	private bool _robloxConveyorActive;
	private uint _rayPassthrough = 0;

	private bool _netEnsureTouchArea = false;

	private CollisionObject3D? _registeredCollisionBody;

	private int _touchedListenerCount = 0;
	private bool _canTouch = false;
	private bool _touchMonitoringUpdateQueued;

	private sealed class TouchContact(Instance? part)
	{
		internal readonly Instance? Part = part;
		internal int Count = 1;
		internal bool RobloxTouchBegan;
	}
	private Dictionary<Physical, TouchContact>? _touchContacts;
	private List<Physical>? _touchContactSnapshot;
	private HashSet<Player>? _remoteTouchContacts;
	private ConditionalWeakTable<Player, SlidingWindowRateLimiter>? _clickRequestRateLimiters;

	public List<CollisionShape3D> CollisionShapes = [];
	public List<CollisionShape3D> AreaCollisionShapes = [];
	public List<CollisionShape3D> CollisionRootShapes = [];
	private HashSet<CollisionShape3D>? _pendingAreaShapes;

	private bool _touchSignalHooksEnabled;
	private PTSignal<Physical>? _touched, _touchEnded;
	private PTSignal? _mouseEnter, _mouseExit;
	private PTSignal<Player>? _clicked;

	[ScriptProperty] public PTSignal<Physical> Touched => _touched ??= CreateTouchSignal<Physical>();
	[ScriptProperty] public PTSignal<Physical> TouchEnded => _touchEnded ??= CreateTouchSignal<Physical>();
	[ScriptProperty] public PTSignal MouseEnter => _mouseEnter ??= new();
	[ScriptProperty] public PTSignal MouseExit => _mouseExit ??= new();
	[ScriptProperty] public PTSignal<Player> Clicked => _clicked ??= CreateTouchSignal<Player>(click: true);
	[ScriptLegacyProperty("MouseLeave")] public PTSignal RobloxMouseLeave => MouseExit;
	[ScriptLegacyProperty("MouseClick")] public PTSignal<Player> RobloxMouseClick => Clicked;
	[ScriptLegacyProperty("RotVelocity")]
	public Polytoria.Scripting.Datatypes.PTVector3 RobloxRotVelocity
	{
		// RigidBody.AngularVelocity already converts its Godot axial vector.
		get => Polytoria.Scripting.Datatypes.PTVector3.FromGDClass(AngularVelocity);
		set => AngularVelocity = value.vector;
	}

	[ScriptLegacyProperty("Velocity")]
	public Polytoria.Scripting.Datatypes.PTVector3 RobloxVelocity
	{
		get => Polytoria.Scripting.Datatypes.PTVector3.FromGDClass(Polytoria.Compatibility.Roblox.RobloxCFrame.ToRoblox(Velocity));
		set => Velocity = Polytoria.Compatibility.Roblox.RobloxCFrame.ToGodot(value.vector);
	}

	[ScriptLegacyMethod("GetMass")]
	public virtual float RobloxGetMass() => this is RigidBody body ? body.Mass : Mathf.Max(MinMass, Size.X * Size.Y * Size.Z);

	[ScriptLegacyMethod("GetConnectedParts")]
	public Physical[] RobloxGetConnectedParts(bool recursive = false)
	{
		List<Physical> parts = [];
		HashSet<Physical> seen = [this];
		CollectNeighbors(this);
		if (recursive)
			for (int i = 0; i < parts.Count; i++) CollectNeighbors(parts[i]);
		return [.. parts];

		void CollectNeighbors(Physical part)
		{
			foreach (Weld weld in Weld.GetWeldsFor(part))
			{
				if (weld.IsDeleted || !weld.Enabled || weld.RobloxSourceClass is not
					("" or "Weld" or "ManualWeld" or "WeldConstraint" or "Snap" or "Glue" or "Motor" or "Motor6D")) continue;
				Instance? other = ReferenceEquals(weld.Part0, part) ? weld.Part1 : weld.Part0;
				if (other is Physical { IsDeleted: false } neighbor && neighbor.LegacyIsA("BasePart") && seen.Add(neighbor))
					parts.Add(neighbor);
			}
		}
	}

	[ScriptLegacyProperty("ResizeIncrement")] public float RobloxResizeIncrement => 1f;
	[ScriptLegacyProperty("ResizeableFaces")] public RobloxFaces RobloxResizeableFaces => RobloxFaces.All();

	[ScriptLegacyMethod("Resize")]
	public bool RobloxResize(RobloxEnumItem face, float delta)
	{
		if (!float.IsFinite(delta)) return false;
		Vector3 normal = face.Name.ToLowerInvariant() switch
		{
			"right" => Vector3.Right,
			"left" => Vector3.Left,
			"top" => Vector3.Up,
			"bottom" => Vector3.Down,
			"back" => Vector3.Back,
			"front" => Vector3.Forward,
			_ => Vector3.Zero,
		};
		if (normal.IsZeroApprox()) return false;
		Vector3 nextSize = Size + normal.Abs() * delta;
		if (nextSize.X < .2f || nextSize.Y < .2f || nextSize.Z < .2f) return false;

		RobloxCFrame frame = RobloxCFrame;
		Basis orientation = frame.Value.Basis.Orthonormalized();
		frame.Value = new Transform3D(orientation, frame.Value.Origin + orientation * normal * (delta * .5f));
		// Transform first: assigning CFrame writes an orthonormal basis, while
		// Size owns the final scale carried by Dynamic's Godot transform.
		RobloxCFrame = frame;
		Size = nextSize;
		return true;
	}

	public event Action<CollisionShape3D>? CollisionShapeAdded;
	public event Action<CollisionShape3D>? CollisionShapeRemoved;

	internal Area3D? PhysicalArea { get; private set; }

	[SyncVar]
	public bool NetEnsureTouchArea
	{
		get => _netEnsureTouchArea;
		set
		{
			_netEnsureTouchArea = value;

			if (_netEnsureTouchArea)
			{
				EnsureTouchArea();
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public virtual bool Anchored
	{
		get => _anchored;
		set
		{
			if (_anchored == value)
			{
				return;
			}

			bool oldVal = _anchored;
			_anchored = value;

			if (oldVal != _anchored)
			{
				UpdateFreeze();
				RefreshRobloxConveyor();
				foreach (Weld weld in Weld.GetWeldsFor(this)) weld.RefreshNativeJoint();
			}

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public virtual bool CanCollide
	{
		get => _canCollide;
		set
		{
			if (_canCollide == value)
			{
				return;
			}

			_canCollide = value;

			UpdateCollision();

			OnPropertyChanged();
		}
	}

	[Editable(CustomPropertyControl = "Bitmap32"), ScriptProperty]
	public virtual uint CollisionLayers
	{
		get => _collisionLayers;
		set
		{
			if (_collisionLayers == value)
			{
				return;
			}

			_collisionLayers = value;

			UpdateCollision();

			OnPropertyChanged();
		}
	}

	[Editable(CustomPropertyControl = "Bitmap32"), ScriptProperty]
	public virtual uint CollisionMask
	{
		get => _collisionMask;
		set
		{
			if (_collisionMask == value)
			{
				return;
			}

			_collisionMask = value;

			UpdateCollision();

			OnPropertyChanged();
		}
	}

	protected virtual uint GetAppliedCollisionLayers()
	{
		return _collisionLayers;
	}

	private uint TouchCollisionMask => Root?.IsRobloxCompatibilityWorld == true ? uint.MaxValue
		: (Root?.RobloxPhysics?.NativeTouchCollisionMask(_collisionMask) ?? _collisionMask) | 2u;

	protected internal void ApplyCollisionObjectLayers()
	{
		CollisionObject3D? collisionObject3D = GetCollisionObject();
		if (!GodotObject.IsInstanceValid(collisionObject3D))
		{
			return;
		}

		if (Root?.IsRobloxCompatibilityWorld == true && Root.RobloxPhysics is { } groups)
		{
			var filter = groups.CompatibilityCollisionFilter(this);
			collisionObject3D!.CollisionLayer = filter.Layer;
			collisionObject3D.CollisionMask = filter.Mask;
			if (GodotObject.IsInstanceValid(PhysicalArea)) PhysicalArea!.CollisionMask = uint.MaxValue;
		}
		else
		{
			collisionObject3D!.CollisionLayer = GetAppliedCollisionLayers();
			collisionObject3D.CollisionMask = _collisionMask;
			// Collision-group assignment can move a live body to another layer
			// after its touch area was created. Keep the area's independent mask
			// current too, including the native Player layer used by contacts.
			if (GodotObject.IsInstanceValid(PhysicalArea)) PhysicalArea!.CollisionMask = TouchCollisionMask;
		}
	}

	private bool _heldToolFreeze;
    private bool IsHeldToolPart
    {
        get
        {
            if (Root?.IsLegacyWorld != true) return false;
            for (Instance? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
                if (ancestor is Tool tool) return tool.Holder != null;
            return false;
        }
    }

	internal void UpdateFreeze()
	{
		// A held tool carries its child bodies with the hand. Independent
		// rigid-body integration would pull those parts away under gravity.
		_heldToolFreeze = IsHeldToolPart;
		bool finalVal = _anchored || _heldToolFreeze || AnchoredWeldAssembly.IsFollower(this) || VehicleWeldAssembly.IsFollower(this);

		if (Root != null && Root.Network != null)
		{
			if (Root.SessionType == World.SessionTypeEnum.Creator || !Root.IsLoaded)
			{
				finalVal = true;
			}

			// Freeze the object on non physics authority
			if (Root.SessionType == World.SessionTypeEnum.Client && Root.Network.LocalPeerID != NetTransformAuthority && ExistInNetwork)
			{
				finalVal = true;
			}

			if (IsHidden)
			{
				finalVal = true;
			}
		}

		ApplyFreeze(finalVal);
		if (!finalVal && Root?.Network?.IsServer == true && Parent is Model rig)
			foreach (var humanoid in rig.GetChildren().OfType<RobloxHumanoid>())
				humanoid.PrepareStandaloneMotor();

		if (Root != null && Root.Network != null)
		{
			// Ignore player
			if (Root.Network.IsServer && this is not Player)
			{
				AutoUpdateNetTransform = finalVal;
			}
		}

		UpdatePhysicsTick();
	}

	protected void UpdatePhysicsTick()
	{
		if (OverridePhysicsProcess) return;
		// Anchored Roblox conveyors still need contact work while their rigid
		// body is frozen. Sleeping ordinary bodies can stop their managed ticks.
		SetPhysicsProcess(_robloxConveyorActive || (!_anchored && !IsAsleep && !IsFrozen));
	}

	internal virtual bool IsFrozen => false;
	internal virtual bool IsAsleep => false;

	protected virtual void ApplyFreeze(bool to) { }

	internal void UpdateCollision()
	{
		if (IsDeleted) return;

		ApplyCollisionObjectLayers();

		if (OverrideCanCollide)
		{
			SetCollisionDisabled(!OverrideCanCollideTo);
			return;
		}

		// Set each collision
		if (!IsHidden)
		{
			// Stop collision override if player's not ready
			if (this is Player plr && !plr.IsReady) { return; }
			bool setTo = !_canCollide;

#if CREATOR
			if (Root != null && Root.SessionType == World.SessionTypeEnum.Creator)
			{
				setTo = false;
			}
#endif

			SetCollisionDisabled(setTo);

			if (setTo)
			{
				// Ensure touch area on non collide-able physicals, so other can still detect this object
				EnsureTouchArea();
			}
		}
		else
		{
			SetCollisionDisabled(true);
		}

#if CREATOR
		RefreshCreatorBound();
#endif
	}

	internal void SetCollisionDisabled(bool disabled)
	{
		foreach (CollisionShape3D c in CollisionShapes.ToArray())
		{
			if (!Node.IsInstanceValid(c)) continue;
			c.Disabled = disabled;
		}
	}

	[Editable, ScriptProperty, SyncVar(Unreliable = true, AllowAuthorWrite = true)]
	public virtual Vector3 Velocity
	{
		get
		{
			if (this is NPC npc)
			{
				return npc.CharacterVelocity;
			}

			return _velocity;
		}
		set
		{
			if (!value.IsFinite()) return;
			_velocity = value;

			var setto = _velocity;

			if (this is Player plr)
			{
				plr.LastVelocity = _velocity;
			}

			if (this is NPC npc)
			{
				npc.CharacterVelocity = setto;
			}

			RefreshRobloxConveyor();

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, SyncVar(Unreliable = true, AllowAuthorWrite = true)]
	public virtual Vector3 AngularVelocity
	{
		get
		{
			return _angularVelocity;
		}
		set
		{
			if (!value.IsFinite()) return;
			_angularVelocity = value;
			OnPropertyChanged();
		}
	}

	[Editable(CustomPropertyControl = "Bitmap32"), ScriptProperty]
	public uint RayPassthrough
	{
		get => _rayPassthrough;
		set
		{
			_rayPassthrough = value;
			OnPropertyChanged();
		}
	}

	public Physical? PhysicalRoot { get; private set; }

	internal bool OverrideCanCollide = false;
	internal bool OverrideCanCollideTo = false;
	internal bool OverridePhysicsProcess = false;

	public override void HiddenChanged(bool to)
	{
		// A joint may live under a different model from the endpoint that
		// just changed visibility. Update that edge even if its own flag stayed put.
		foreach (Weld weld in Weld.GetWeldsFor(this).ToArray()) weld.RefreshNativeJoint();
		if (to) AnchoredWeldAssembly.InvalidatePart(this);
		UpdateCollision();
		// Hidden storage freezes bodies; reparenting into the live world must
		// reevaluate that freeze even when authored Anchored did not change.
		UpdateFreeze();

		if (!to && PhysicalArea != null && _pendingAreaShapes is { Count: > 0 } pendingShapes)
		{
			// create pending shapes
			foreach (var shape in pendingShapes.ToArray())
			{
				if (Node.IsInstanceValid(shape))
					CreateAreaShape(shape);
			}

			pendingShapes.Clear();
		}

		foreach (CollisionShape3D c in AreaCollisionShapes)
		{
			c.Disabled = to;
		}

		base.HiddenChanged(to);
	}

	private Physical? FindPhysicalRoot()
	{
		Physical? root = null;
		Instance? current = Parent;
		var groups = Root?.IsRobloxCompatibilityWorld == true ? Root.RobloxPhysics : null;
		string? group = groups?.RaycastGroup(this);

		// Find physical until parent is not physical (top physical as root)
		while (current != null)
		{
			Type ct = current.GetType();
            // Roblox Tool is a container. Its Handle remains a real BasePart
            // with its own collider and world pose, including after a drop.
            if (Root?.IsLegacyWorld == true && current is Tool) break;

			if (current is Physical pr)
			{
				// A Godot body has one layer and mask for all its shapes.
				if (groups != null && groups.RaycastGroup(pr) != group) break;
				root = pr;
			}
			else
			{
				break;
			}

			if (ct.IsDefined(typeof(PhysicalRootStopAttribute), false))
			{
				break;
			}

			current = current.Parent;
		}
		return root;
	}

	private bool _collisionGroupRootRefreshQueued;

	internal void RefreshCollisionGroupRoot()
	{
		if (!Globals.UseNodes || IsDeleted || IsDetachedTerrainCopy || _collisionGroupRootRefreshQueued
			|| ReferenceEquals(PhysicalRoot, FindPhysicalRoot())) return;
		_collisionGroupRootRefreshQueued = true;
		PT.CallDeferred(() =>
		{
			_collisionGroupRootRefreshQueued = false;
			if (IsDeleted || IsDetachedTerrainCopy || !GodotObject.IsInstanceValid(GDNode)) return;
			var root = FindPhysicalRoot();
			if (ReferenceEquals(PhysicalRoot, root)) return;
			PhysicalRoot = root;
			foreach (var shape in CollisionShapes.ToArray()) PostCollisionShapeUpdate(shape);
		});
	}

	public override void EnterTree()
	{
		Physical? previousRoot = PhysicalRoot;
		PhysicalRoot = FindPhysicalRoot();
		base.EnterTree();
		if (Root?.IsRobloxCompatibilityWorld == true) ApplyCollisionObjectLayers();

		// A standalone body's shapes and touch mirrors move with its own node.
		// Reparenting a containing model does not change their binding. Shared
		// shapes still need a refresh because their remote links cross bodies.
		if (previousRoot != null || PhysicalRoot != null || VehicleWeldAssembly.IsFollower(this))
		{
			foreach (CollisionShape3D item in CollisionShapes.ToArray())
				PostCollisionShapeUpdate(item);
		}
		// Reparenting a ready part out of a held tool can leave both Anchored
		// and IsHidden unchanged. Resume its simulator before the caller sets
		// launch velocity, even when Ready will not run again.
		if (IsPropReady && _heldToolFreeze != IsHeldToolPart) OnRootReady();
	}

	public override void Init()
	{
		SetExistingTouchSignalHooks(true);

		base.Init();

		ApplyFreeze(true);

		if (!IsDetachedTerrainCopy) _proxyToPhysical[GDNode] = this;

		if (this is Entity e)
		{
			e.GDRigidBody.GravityScale = 2;
		}

		if (Root != null && !IsDetachedTerrainCopy)
		{
			if (Root.IsLoaded)
			{
				OnRootReady();
			}
			else
			{
				Root.Loaded.Once(OnRootReady);
			}
		}
	}

	public override void PreDelete()
	{
		AnchoredWeldAssembly.InvalidatePart(this);
		Root?.Network?.ForgetHannabonOwnedPhysics(this);
		ClearTerrainBodyContacts();
		ClearCollisionBody();
		Root?.Loaded.Disconnect(OnRootReady);
		// _proxyToPhysical.Remove(PhysicalArea);
		if (GDNode != null)
		{
			_proxyToPhysical.Remove(GDNode);
		}

		if (PhysicalArea != null)
		{
			_proxyToPhysical.Remove(PhysicalArea);

			PhysicalArea.AreaEntered -= AreaEntered;
			PhysicalArea.AreaExited -= AreaExited;

			PhysicalArea.BodyShapeEntered -= BodyShapeEntered;
			PhysicalArea.BodyShapeExited -= BodyShapeExited;
			PhysicalArea.TreeExiting -= ClearTerrainBodyContacts;

			if (Node.IsInstanceValid(PhysicalArea))
			{
				PhysicalArea.QueueFree();
			}

			PhysicalArea = null;
		}

		AreaCollisionShapes.Clear();
		CollisionRootShapes.Clear();
		CollisionShapes.Clear();
		_touchContacts?.Clear();
		_touchContactSnapshot?.Clear();
		ClearRemoteTouchContacts();

		SetExistingTouchSignalHooks(false);

		base.PreDelete();
	}

	private PTSignal<T> CreateTouchSignal<T>(bool validate = false, bool click = false)
	{
		PTSignal<T> signal = new();
		if (_touchSignalHooksEnabled) SetTouchSignalHooks(signal, true, validate, click);
		return signal;
	}

	private void SetExistingTouchSignalHooks(bool enabled)
	{
		if (_touchSignalHooksEnabled == enabled) return;
		_touchSignalHooksEnabled = enabled;
		SetTouchSignalHooks(_touched, enabled);
		SetTouchSignalHooks(_touchEnded, enabled);
		SetTouchSignalHooks(_clicked, enabled, click: true);
		SetTouchSignalHooks(_robloxTouched, enabled, validate: true);
		SetTouchSignalHooks(_robloxTouchEnded, enabled, validate: true);
	}

	private void SetTouchSignalHooks(PTSignal? signal, bool enabled, bool validate = false, bool click = false)
	{
		if (signal == null) return;
		if (enabled)
		{
			if (validate) signal.BeforeConnect = ValidateRobloxTouchConnection;
			if (click) signal.Subscribed += OnClickSubscribed;
			signal.Subscribed += OnTouchSubscribed;
			signal.Unsubscribed += OnTouchUnsubscribed;
		}
		else
		{
			if (validate) signal.BeforeConnect = null;
			if (click) signal.Subscribed -= OnClickSubscribed;
			signal.Subscribed -= OnTouchSubscribed;
			signal.Unsubscribed -= OnTouchUnsubscribed;
		}
	}

	protected override PTSignal? GetSignalForCleanup(PropertyInfo property)
	{
		if (property.DeclaringType != typeof(Physical)) return base.GetSignalForCleanup(property);
		return property.Name switch
		{
			nameof(Touched) => _touched,
			nameof(TouchEnded) => _touchEnded,
			nameof(RobloxTouched) => _robloxTouched,
			nameof(RobloxTouchEnded) => _robloxTouchEnded,
			nameof(MouseEnter) => _mouseEnter,
			nameof(MouseExit) or nameof(RobloxMouseLeave) => _mouseExit,
			nameof(Clicked) or nameof(RobloxMouseClick) => _clicked,
			_ => base.GetSignalForCleanup(property)
		};
	}

	internal void InvokeMouseEnter() => _mouseEnter?.Invoke();
	internal void InvokeMouseExit() => _mouseExit?.Invoke();

	public override void Ready()
	{
		RefreshCollisionBody();
		// Late joins and freshly cloned bodies must inherit the current group
		// matrix without waiting for a later group registration or edit.
		if (Root?.IsLegacyWorld == true && Root.RobloxPhysics is { } groups)
			groups.ApplyPartCollisionMask(this);

		foreach (CollisionShape3D shape in CollisionShapes.ToArray())
		{
			AttachCollisionShape(shape);
			EnsureRemoteTransform(shape);
		}

		UpdateCollision();
		UpdateFreeze();
		// Imported Roblox properties can be assigned before the Godot node is
		// ready. Re-evaluate after collision/touch infrastructure exists so an
		// anchored part with Velocity becomes an active conveyor on first boot.
		RefreshRobloxConveyor();
		base.Ready();
	}

	private CollisionObject3D? GetCollisionObject()
	{
		return GDNode as CollisionObject3D;
	}

	private void RefreshCollisionBody()
	{
		if (IsDetachedTerrainCopy) return;
		CollisionObject3D? body = GetCollisionObject();
		if (_registeredCollisionBody == body)
			return;

		if (_registeredCollisionBody != null)
		{
			_bodyToPhysical.Remove(_registeredCollisionBody);
		}

		_registeredCollisionBody = body;

		if (body != null)
		{
			_bodyToPhysical[body] = this;
		}
	}

	private void ClearCollisionBody()
	{
		if (_registeredCollisionBody != null)
		{
			_bodyToPhysical.Remove(_registeredCollisionBody);
			_registeredCollisionBody = null;
		}
	}

	public static Physical? GetPhysicalFromBody(CollisionObject3D body)
	{
		if (_bodyToPhysical.TryGetValue(body, out Physical? val)) return val;
		return null;
	}

	private void OnTouchSubscribed()
	{
		_touchedListenerCount++;
		EnableCanTouch();
	}

	private void OnTouchUnsubscribed()
	{
		_touchedListenerCount--;
		if (_touchedListenerCount <= 0 && !_robloxConveyorActive)
		{
			DisableCanTouch();
		}
	}

	private void RefreshRobloxConveyor()
	{
		_robloxConveyorActive = Anchored && !TryApplyRobloxConveyorSurfaceVelocity(_velocity)
			&& !_velocity.IsZeroApprox();
		if (_robloxConveyorActive)
		{
			EnableCanTouch();
			SetPhysicsProcess(true);
		}
		else
		{
			if (_touchedListenerCount <= 0) DisableCanTouch();
			if (Anchored && !OverridePhysicsProcess) SetPhysicsProcess(false);
		}
	}

	protected virtual bool TryApplyRobloxConveyorSurfaceVelocity(Vector3 velocity) => false;

	private void ApplyRobloxConveyorVelocity()
	{
		if (!_robloxConveyorActive || _touchContacts is not { Count: > 0 } contacts) return;
		var snapshot = _touchContactSnapshot ??= [];
		snapshot.Clear();
		snapshot.AddRange(contacts.Keys);
		try
		{
			// A velocity callback can delete this conveyor and clear the snapshot.
			// An indexed walk tolerates that; a List enumerator would throw.
			for (int i = 0; i < snapshot.Count && !IsDeleted; i++)
			{
				Physical physical = snapshot[i];
				if (physical.IsDeleted || physical.Anchored) continue;
				Vector3 velocity = physical.Velocity;
				if (!Mathf.IsZeroApprox(_velocity.X)) velocity.X = _velocity.X;
				if (!Mathf.IsZeroApprox(_velocity.Y)) velocity.Y = _velocity.Y;
				if (!Mathf.IsZeroApprox(_velocity.Z)) velocity.Z = _velocity.Z;
				physical.Velocity = velocity;
			}
		}
		finally { snapshot.Clear(); }
	}

	private void OnClickSubscribed()
	{
		NetEnsureTouchArea = true;
	}

	private void OnRootReady()
	{
		if (!IsDeleted && !IsDetachedTerrainCopy) UpdateFreeze();
	}

	internal void RefreshPrivateTerrainPhysics(bool isPrivate)
	{
		Root?.Loaded.Disconnect(OnRootReady);
		if (isPrivate)
		{
			if (GDNode != null) _proxyToPhysical.Remove(GDNode);
			ClearCollisionBody();
			ClearTerrainBodyContacts();
			_touchContacts?.Clear();
			ClearRemoteTouchContacts();
		}
		else if (InvokedEntry && GodotObject.IsInstanceValid(GDNode))
		{
			_proxyToPhysical[GDNode] = this;
			RefreshCollisionBody();
			if (Root?.IsLoaded == true) OnRootReady();
			else Root?.Loaded.Once(OnRootReady);
		}
		if (this is RigidBody rigidBody) rigidBody.SetPrivateTerrainSleepSignal(isPrivate);
		BindPhysicalArea(!isPrivate);
	}

	internal void EnableCanTouch()
	{
		EnsureTouchArea();

		if (!_canTouch)
		{
			_canTouch = true;
			QueueTouchMonitoringUpdate();
		}
	}

	internal void DisableCanTouch()
	{
		if (_canTouch)
		{
			_canTouch = false;
			QueueTouchMonitoringUpdate();
		}
	}

	private void QueueTouchMonitoringUpdate()
	{
		if (_touchMonitoringUpdateQueued) return;
		_touchMonitoringUpdateQueued = true;
		// Subscription changes occur inside tree-exit/entry and contact signals.
		// Clearing Area3D's overlap maps there invalidates its active callbacks.
		// Apply only the final requested state after the transition has finished.
		PT.CallDeferred(() =>
		{
			_touchMonitoringUpdateQueued = false;
			var area = PhysicalArea;
			if (IsDeleted || area == null || !Node.IsInstanceValid(area) || area.IsQueuedForDeletion()) return;
			if (area.Monitoring != _canTouch) area.Monitoring = _canTouch;
		});
	}

	protected void UpdateVelocityInternal(Vector3 vel)
	{
		_velocity = vel;
	}

	public override void PhysicsProcess(double delta)
	{
		// Global physics delegates are invoked from a snapshot. Another body or
		// a transform callback may have destroyed this part earlier in this tick.
		if (IsDeleted || IsDetachedTerrainCopy || !GodotObject.IsInstanceValid(GDNode3D) || GDNode3D.IsQueuedForDeletion()) return;
		ApplyRobloxConveyorVelocity();
		bool asleep = IsAsleep;
		UpdateTransformTick(delta);
		if (IsDeleted || !GodotObject.IsInstanceValid(GDNode3D) || GDNode3D.IsQueuedForDeletion()) return;
		if (Root == null || Root?.Network == null) { return; }

		bool localSim = NetTransformAuthority == Root.Network.LocalPeerID || !ExistInNetwork;
		if (localSim && !Anchored && !asleep && !VehicleWeldAssembly.IsFollower(this)
			&& GDNode3D is RigidBody3D body && !body.Freeze && this is not (Player or NPC))
			Root.Network.ApplyTerrainBuoyancy(this, body, delta);

		// Sync if has authority and not anchored, if so. sync in interval
		if (NetTransformAuthority == Root.Network.LocalPeerID && !Anchored && !asleep
			&& !VehicleWeldAssembly.IsFollower(this))
		{
			UpdateNetTransform();
		}

		if (localSim && !Anchored && !asleep && !VehicleWeldAssembly.IsFollower(this) && this is Part part)
		{
			Root.Bridge?.MarkMoved(part);
		}
		base.PhysicsProcess(delta);
	}

	[ScriptMethod]
	public void SetNetworkAuthority(Player? plr)
	{
		if (!Root.Network.IsServer) throw new InvalidOperationException("Set authority can only be called from server");
		if (plr != null && !Root.Network.IsCurrentPlayerSession(plr))
			throw new ArgumentException("Network owner must be a current player session in this world.", nameof(plr));
		// Only the canonical vehicle body publishes an assembled pose. A grab or
		// release initiated on a welded follower must therefore transfer the root's
		// authority, or the new owner would control a frozen, unpublished body.
		if (VehicleWeldAssembly.GetRoot(this) is Physical assemblyRoot && assemblyRoot != this)
		{
			assemblyRoot.SetNetworkAuthority(plr);
			return;
		}

		int peerId = plr?.PeerID ?? 1;
		// Native authority changes revoke a previous browser intention grant.
		// Only the explicit Roblox SetNetworkOwner API issues a fresh grant.
		Root.Network.GrantHannabonOwnedPhysics(this, null);
		// Browser peers send intentions, not native ENet physics transforms.
		// Delegating a body to them freezes its only authoritative simulator.
		if (plr != null && Root.Network.IsHannabonBrowserPeer(peerId))
			peerId = Root.Network.LocalPeerID;
		NetTransformAuthority = peerId;
		RpcId(peerId, nameof(NetGivenAuthority));
		UpdateFreeze();

		// if is RigidBody, give authority to child too
		if (this is RigidBody)
		{
			foreach (var item in GetChildren())
			{
				if (item is Physical phy && VehicleWeldAssembly.GetRoot(phy) != this)
				{
					phy.SetNetworkAuthority(plr);
				}
			}
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetGivenAuthority()
	{
		NetTransformAuthority = Root.Network.LocalPeerID;
		UpdateFreeze();
	}

	/// <summary>
	/// Add collision shape, this is used for mirroring collision shapes to other body types
	/// </summary>
	/// <param name="collisionShape"></param>
	internal void AddCollisionShape(CollisionShape3D collisionShape)
	{
		TagQueryShapeOwner(collisionShape);
		if (CollisionShapes.Contains(collisionShape)) return;
		CollisionShapes.Add(collisionShape);
        // A mesh or compound-body refresh can add shapes after CanCollide was
        // assigned. New CollisionShape3D nodes default to enabled; inherit the
        // part's current policy before attaching them to a live physics body.
        if (OverrideCanCollide) collisionShape.Disabled = !OverrideCanCollideTo;
        else if (this is not Player player || player.IsReady)
        {
            bool disabled = IsHidden || !_canCollide;
#if CREATOR
            if (!IsHidden && Root?.SessionType == World.SessionTypeEnum.Creator) disabled = false;
#endif
            collisionShape.Disabled = disabled;
        }
		AttachCollisionShape(collisionShape);
		EnsureRemoteTransform(collisionShape);
		CollisionShapeAdded?.Invoke(collisionShape);

		CreateAreaShape(collisionShape);
	}

	/// <summary>
	/// This function must be called if collision shape has been updated
	/// </summary>
	/// <param name="collisionShape">Target collision shape</param>
	internal void PostCollisionShapeUpdate(CollisionShape3D collisionShape)
	{
		RemoveCollisionShape(collisionShape, false, false);
		AddCollisionShape(collisionShape);
	}

	/// <summary>
	/// Remove collision shape from the mirror
	/// </summary>
	/// <param name="collisionShape">Target collision shape</param>
	/// <param name="free">Free the shape now?</param>
	internal void RemoveCollisionShape(CollisionShape3D collisionShape, bool free = true, bool revert = true)
	{
		if (!CollisionShapes.Contains(collisionShape)) return;
		CollisionShapes.Remove(collisionShape);
		_pendingAreaShapes?.Remove(collisionShape);

		if (free)
			_remoteLinkConfigs.Remove(collisionShape);

		CleanupTrackedNodes(collisionShape, static state => state.TouchAreaNodes, true);
		CleanupTrackedNodes(collisionShape, static state => state.CollisionSyncNodes, false);

		// A same-operation rebind goes directly to its next body. Moving back
		// through the original parent rebuilds remote links and touch mirrors.
		if (revert && !free) RevertCollisionShape(collisionShape);
		else CollisionRootShapes.Remove(collisionShape);

		CollisionShapeRemoved?.Invoke(collisionShape);

		if (free)
		{
			collisionShape.QueueFree();
		}
	}

	private void CleanupTrackedNodes(CollisionShape3D collisionShape, Func<TrackedNodesState, List<Node>> selector, bool removeAreaShapes)
	{
		if (!_trackedNodes.TryGetValue(collisionShape, out TrackedNodesState? state)) return;

		List<Node> createdNodes = selector(state);
		foreach (Node node in createdNodes)
		{
			if (node != null && Node.IsInstanceValid(node))
			{
				if (node is RemoteTransform3D remote) remote.RemotePath = new NodePath();
				if (removeAreaShapes && node is CollisionShape3D shape)
				{
					AreaCollisionShapes.Remove(shape);
				}

				node.QueueFree();
			}
		}

		createdNodes.Clear();

		if (state.TouchAreaNodes.Count == 0 && state.CollisionSyncNodes.Count == 0)
		{
			_trackedNodes.Remove(collisionShape);
		}
	}

	internal void ClearCollisionShapes()
	{
		foreach (CollisionShape3D collision in CollisionShapes.ToArray())
		{
			RemoveCollisionShape(collision);
		}
	}


	private void CreateAreaShape(CollisionShape3D origin)
	{
		if (!Node.IsInstanceValid(origin)) return;

		// If is hidden, don't create area shape yet
		if (IsHidden && PhysicalRoot == null)
		{
			(_pendingAreaShapes ??= []).Add(origin);
			return;
		}

		CreateAreaShapeInternal(origin);
	}

	internal static void SetRemoteLinkTarget(CollisionShape3D collisionShape, Node? target)
	{
		RemoteLinkConfig config = _remoteLinkConfigs.GetOrCreateValue(collisionShape);
		config.Target = target != null && Node.IsInstanceValid(target) ? target : null;
	}

	internal static void SetRemoteLinkOffset(CollisionShape3D collisionShape, Vector3 offset)
	{
		RemoteLinkConfig config = _remoteLinkConfigs.GetOrCreateValue(collisionShape);
		config.Offset = offset;
		config.HasOffset = true;
	}

	protected static void SetRemoteLinkLocalPose(CollisionShape3D collisionShape, Transform3D? pose)
	{
		if (pose.HasValue) _remoteLinkConfigs.GetOrCreateValue(collisionShape).LocalPose = pose;
		else if (_remoteLinkConfigs.TryGetValue(collisionShape, out var config)) config.LocalPose = null;
	}

	protected static Transform3D? GetRemoteLinkLocalPose(CollisionShape3D collisionShape) =>
		GetRemoteLinkConfig(collisionShape)?.LocalPose;

	private static RemoteLinkConfig? GetRemoteLinkConfig(CollisionShape3D collisionShape)
	{
		if (_remoteLinkConfigs.TryGetValue(collisionShape, out RemoteLinkConfig? config))
		{
			return config;
		}

		return null;
	}

	private static TrackedNodesState GetTrackedNodesState(CollisionShape3D collisionShape)
	{
		return _trackedNodes.GetOrCreateValue(collisionShape);
	}

	private static bool HasValidTrackedNodes(CollisionShape3D collisionShape, Func<TrackedNodesState, List<Node>> selector)
	{
		if (!_trackedNodes.TryGetValue(collisionShape, out TrackedNodesState? state))
		{
			return false;
		}

		List<Node> trackedNodes = selector(state);
		for (int i = trackedNodes.Count - 1; i >= 0; i--)
		{
			Node node = trackedNodes[i];
			if (node != null && Node.IsInstanceValid(node))
			{
				return true;
			}

			trackedNodes.RemoveAt(i);
		}

		if (state.TouchAreaNodes.Count == 0 && state.CollisionSyncNodes.Count == 0)
		{
			_trackedNodes.Remove(collisionShape);
		}

		return false;
	}

	private static void SetTrackedNodes(CollisionShape3D collisionShape, Func<TrackedNodesState, List<Node>> selector, IEnumerable<Node> nodes)
	{
		TrackedNodesState state = GetTrackedNodesState(collisionShape);
		List<Node> trackedNodes = selector(state);
		trackedNodes.RemoveAll(node => !Node.IsInstanceValid(node));
		trackedNodes.AddRange(nodes);
	}

	private void AttachRemoteLinkNode(CollisionShape3D origin, Node3D scaleNode)
	{
		RemoteLinkConfig? config = GetRemoteLinkConfig(origin);
		if (config?.LocalPose is { } localPose)
		{
			GDNode.AddChild(scaleNode, @internal: Node.InternalMode.Back);
			scaleNode.Transform = localPose;
			return;
		}
		Node? target = config?.Target ?? (this as Part)?.GetPrimitiveCollisionLinkTarget(origin);

		if (target != null && Node.IsInstanceValid(target))
		{
			target.AddChild(scaleNode, @internal: Node.InternalMode.Back);
		}
		else
		{
			GDNode.AddChild(scaleNode, @internal: Node.InternalMode.Back);
		}

		scaleNode.Position = config is { HasOffset: true } ? config.Offset : Vector3.Zero;
	}

	private RemoteTransform3D CreateRemoteLinkNode(CollisionShape3D origin, Node target)
	{
		RemoteTransform3D rt = new()
		{
			UseGlobalCoordinates = true
		};

		AttachRemoteLinkNode(origin, rt);

		rt.RemotePath = rt.GetPathTo(target);
		return rt;
	}

	private void EnsureRemoteTransform(CollisionShape3D origin)
	{
		if (!Node.IsInstanceValid(origin)) return;
		if (this is Part part && part.SyncOwnedCollisionShape(origin)) return;

		if (HasValidTrackedNodes(origin, static state => state.CollisionSyncNodes))
		{
			return;
		}

		RemoteTransform3D remoteTransform = CreateRemoteLinkNode(origin, origin);
		SetTrackedNodes(origin, static state => state.CollisionSyncNodes, [remoteTransform]);
	}

	private void CreateAreaShapeInternal(CollisionShape3D origin)
	{
		if (!Node.IsInstanceValid(origin) || origin.Shape == null) return;
		if (PhysicalArea == null && PhysicalRoot == null) return;

		Shape3D sharedShape = origin.Shape;
		List<Node> trackedNodes = GetTrackedNodesState(origin).TouchAreaNodes;

		void EnsureLinkedShape(Area3D parent)
		{
			// A child can already have a mirror on the assembly root when it
			// later gains a click or touch listener and creates its own area.
			// Keep the root mirror tracked so shape updates and removal can free it.
			foreach (Node node in trackedNodes)
				if (node is CollisionShape3D shape && Node.IsInstanceValid(shape)
					&& !shape.IsQueuedForDeletion() && shape.GetParent() == parent) return;

			CollisionShape3D newShape = new()
			{
				Shape = sharedShape,
				Disabled = IsHidden,
			};

			parent.AddChild(newShape);
			trackedNodes.Add(newShape);

			RemoteTransform3D rt = new()
			{
				UseGlobalCoordinates = true,
				Scale = new(1.01f, 1.01f, 1.01f)
			};
			trackedNodes.Add(rt);

			// Truss members already carry their own position, rotation, and box
			// dimensions. The primitive proxy would apply the whole part's scale.
			if (this is Part { Shape: Part.ShapeEnum.Truss })
				origin.AddChild(rt, @internal: Node.InternalMode.Back);
			else
				AttachRemoteLinkNode(origin, rt);

			rt.RemotePath = rt.GetPathTo(newShape);
			AreaCollisionShapes.Add(newShape);
		}

		if (PhysicalArea != null) EnsureLinkedShape(PhysicalArea);
		if (PhysicalRoot != null)
		{
			PhysicalRoot.EnsureTouchArea();
			if (PhysicalRoot.PhysicalArea is { } rootArea) EnsureLinkedShape(rootArea);
		}
	}

	public static Physical? GetPhysicalFromCollider(Node collider)
	{
		if (_proxyToPhysical.TryGetValue(collider, out Physical? val)) return val;
		return null;
	}

	public static Physical? GetPhysicalFromBodyShape(CollisionObject3D body)
	{
		if (_bodyToPhysical.TryGetValue(body, out Physical? val))
			return val;

		return null;
	}

	private Node GetCollisionShapeRoot()
	{
		if (VehicleWeldAssembly.ShapeRoot(this) is Node assemblyRoot) return assemblyRoot;
		if (PhysicalRoot != null)
		{
			return PhysicalRoot.GDNode;
		}

		return GDNode;
	}

	private void AttachCollisionShape(CollisionShape3D origin)
	{
		if (!Node.IsInstanceValid(origin)) return;
		TagQueryShapeOwner(origin);

		Node targetRoot = GetCollisionShapeRoot();
		if (!Node.IsInstanceValid(targetRoot)) return;

		if (origin.GetParent() == targetRoot)
		{
			if (!CollisionRootShapes.Contains(origin))
			{
				CollisionRootShapes.Add(origin);
			}
			return;
		}

		Transform3D global = origin.GlobalTransform;

		origin.Reparent(targetRoot);
		origin.GlobalTransform = global;

		CollisionRootShapes.Remove(origin);
		CollisionRootShapes.Add(origin);
	}

	private void RevertCollisionShape(CollisionShape3D origin)
	{
		if (!Node.IsInstanceValid(origin)) return;

		if (origin.GetParent() == GDNode)
		{
			CollisionRootShapes.Remove(origin);
			return;
		}

		Transform3D global = origin.GlobalTransform;

		origin.Reparent(GDNode);
		origin.GlobalTransform = global;

		CollisionRootShapes.Remove(origin);
	}

	internal void ApplyForceFromPlayer(Vector3 force, double delta)
	{
		Physical owner = VehicleWeldAssembly.GetRoot(this) ?? PhysicalRoot ?? this;
		if (owner.Anchored || owner.GDNode is not RigidBody3D body || body.Freeze) return;
		HannabonCharacterPhysics.ApplyPlayerPush(body, force, (float)delta);
	}

	internal void PushFromPlayer(Vector3 requestedVelocity, Vector3 contactDirection, double delta)
	{
		Physical owner = VehicleWeldAssembly.GetRoot(this) ?? PhysicalRoot ?? this;
		if (owner.Anchored || owner.GDNode is not RigidBody3D body || body.Freeze) return;
		HannabonCharacterPhysics.PushContact(body, requestedVelocity, contactDirection, (float)delta);
	}

	private void AreaEntered(Area3D area)
	{
		if (!_canTouch) return;
		Physical? p = GetPhysicalFromCollider(area);
		if (p != null)
		{
			InternalInvokeTouched(p);
		}
	}

	private void AreaExited(Area3D area)
	{
		Physical? p = GetPhysicalFromCollider(area);
		if (p != null)
		{
			InternalInvokeTouchEnded(p);
		}
	}

	private void BodyShapeEntered(Rid bodyRid, Node3D body, long bodyShapeIndex, long localShapeIndex)
	{
		if (!_canTouch) return;
        if (EnterTerrainBodyContact(bodyRid,body,bodyShapeIndex,localShapeIndex)) return;
		if (body is not CollisionObject3D collisionBody)
			return;

		Physical? p = GetPhysicalFromBodyShape(collisionBody);
		if (p != null)
		{
			InternalInvokeTouched(p);
		}
	}

	private void BodyShapeExited(Rid bodyRid, Node3D body, long bodyShapeIndex, long localShapeIndex)
	{
        if (ExitTerrainBodyContact(bodyRid,bodyShapeIndex,localShapeIndex)) return;
		if (body is not CollisionObject3D collisionBody)
			return;

		Physical? p = GetPhysicalFromBodyShape(collisionBody);
		if (p != null)
		{
			InternalInvokeTouchEnded(p);
		}
	}

	internal Rid GetRid()
	{
		if (PhysicalArea != null)
		{
			return PhysicalArea.GetRid();
		}

		return GetCollisionObject()?.GetRid() ?? default;
	}

	internal Rid[] GetRids()
	{
		List<Rid> rids = [];
		if (PhysicalArea != null)
		{
			rids.Add(PhysicalArea.GetRid());
		}

		if (GetCollisionObject() is CollisionObject3D val)
		{
			rids.Add(val.GetRid());
		}

		return [.. rids];
	}

	internal void InvokeTouched(Physical hit)
	{
		//if (!IsInstanceValid(this) || !IsInsideTree()) return;
		InternalInvokeTouched(hit);
		Rpc(nameof(NetInvokeTouched), hit.NetworkedObjectID);
	}

	internal void InvokeTouchEnded(Physical hit)
	{
		InternalInvokeTouchEnded(hit);
		Rpc(nameof(NetInvokeTouchEnded), hit.NetworkedObjectID);
	}

	internal void InvokeClicked(Player by)
	{
		InternalInvokeClicked(by);
		RpcId(1, nameof(NetInvokeClicked), by.NetworkedObjectID);
	}

	internal void InvokeRobloxClick(Player by)
	{
		InvokeClicked(by);
		foreach (InteractionPrompt detector in GetDescendants().OfType<InteractionPrompt>())
		{
			if (string.Equals(detector.RobloxSourceClass, "ClickDetector", StringComparison.OrdinalIgnoreCase) &&
				detector.CanRobloxClick(by))
				detector.InvokeRobloxClick(by);
		}
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable, AllowToServerOnly = false)]
	private void NetInvokeTouched(string touchedBy)
	{
		Player? plr = ResolveRemoteContactPlayer(touchedBy);
		if (plr != null && !plr.IsDead && IsTouchedValid(plr) && (_remoteTouchContacts ??= []).Add(plr))
		{
			plr.TrackRemoteTouchContactOwner(this);
			InternalInvokeTouched(plr);
		}
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable, AllowToServerOnly = false)]
	private void NetInvokeTouchEnded(string touchedBy)
	{
		Player? plr = ResolveRemoteContactPlayer(touchedBy);
		if (plr != null) EndRemoteTouchContact(plr);
	}

	internal void EndRemoteTouchContact(Player player)
	{
		if (_remoteTouchContacts?.Remove(player) != true) return;
		player.UntrackRemoteTouchContactOwner(this);
		InternalInvokeTouchEnded(player);
	}

	private void ClearRemoteTouchContacts()
	{
		if (_remoteTouchContacts is not { Count: > 0 } contacts) return;
		foreach (Player player in contacts.ToArray())
			player.UntrackRemoteTouchContactOwner(this);
		contacts.Clear();
	}

	private Player? ResolveRemoteContactPlayer(string networkID)
	{
		if (Root.GetNetObjectFromID(networkID) is not Player player) return null;
		if (Root.Network.IsServer && (RemoteSenderId <= 1 || player.PeerID != RemoteSenderId
			|| !Root.Network.IsCurrentPlayerSession(player))) return null;
		return player;
	}

	private bool IsTouchedValid(Player plr)
	{
		// Check if player position is in vaild range
		return GetSelfBound().Grow(TouchedGapCheck).HasPoint(plr.GetGlobalPosition());
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetInvokeClicked(string touchedBy)
	{
		Player? plr = ResolveRemoteContactPlayer(touchedBy);
		if (plr != null && CanAcceptRemoteClick(plr))
		{
			if (!IsRobloxClickValid(plr)) return;
			InternalInvokeClicked(plr);
		}
	}

	private bool CanAcceptRemoteClick(Player player) =>
		!Root.Network.IsServer || System.Threading.LazyInitializer.EnsureInitialized(ref _clickRequestRateLimiters).GetValue(player,
			static _ => new SlidingWindowRateLimiter(10, TimeSpan.FromSeconds(1))).TryAccept();

	private bool IsRobloxClickValid(Player player)
	{
		return GetSelfBound().Grow(64f).HasPoint(player.GetGlobalPosition());
	}

	private void InternalInvokeTouched(Physical physical)
	{
		if (physical == this) return;
		// Ignore dead NPCs, their position could be inaccurate
		if (physical is NPC npc && npc.IsDead) return;

		// Ignore player that's not ready
		if (physical is Player plr && !plr.IsReadyForContact) return;

		var contacts = _touchContacts ??= [];
		if (contacts.TryGetValue(physical, out var existing))
		{
			existing.Count++;
			return;
		}

		Instance? touchedPart = RobloxContactPart(physical);
		var contact = new TouchContact(touchedPart);
		contacts.Add(physical, contact);
		_touched?.Invoke(physical);
		// Native handlers may replace the character or retire/reenter this
		// contact. That old collision must never target the replacement facade.
		if (!(Anchored && physical.Anchored) && CanTouch && physical.CanTouch && !IsDeleted && !physical.IsDeleted
			&& touchedPart is { IsDeleted: false, IsHidden: false }
			&& contacts.TryGetValue(physical,out var currentContact)
			&& ReferenceEquals(currentContact,contact)&&ReferenceEquals(RobloxContactPart(physical),touchedPart))
		{
			contact.RobloxTouchBegan = true;
			_robloxTouched?.Invoke(touchedPart);
		}
	}

	private void InternalInvokeTouchEnded(Physical physical)
	{
		// Ignore player that's not ready
		if (physical is Player plr && !plr.IsReady) return;

		if (_touchContacts is not { } contacts || !contacts.TryGetValue(physical, out var contact))
			return;

		if (contact.Count > 1)
		{
			contact.Count--;
			return;
		}

		contacts.Remove(physical);
		Instance? endedPart = contact.Part;
		_touchEnded?.Invoke(physical);
		if (contact.RobloxTouchBegan && CanTouch && physical.CanTouch && !IsDeleted && !physical.IsDeleted
			&& endedPart is { IsDeleted: false, IsHidden: false }&&!contacts.ContainsKey(physical)
			&& ReferenceEquals(RobloxContactPart(physical),endedPart))
			_robloxTouchEnded?.Invoke(endedPart);
	}

	private void InternalInvokeClicked(Player by)
	{
		_clicked?.Invoke(by);
	}

	protected void EnsureTouchArea()
	{
		if (PhysicalArea != null) return;
		if (!Node.IsInstanceValid(GDNode3D)) return;

		PhysicalArea = new()
		{
			Monitorable = true,
			Monitoring = _canTouch,
			Scale = new(1.01f, 1.01f, 1.01f)
		};

		// The area's mask is independent of the body's mask. Leaving it at
		// Godot's default (layer 1 only) misses Players, whose body is on layer 2.
		// Browser players rely on these server contacts instead of a native
		// client's OnNetReady touch relay, including the Seat's sit-on-touch path.
		PhysicalArea.CollisionMask = TouchCollisionMask;

		BindPhysicalArea(!IsDetachedTerrainCopy);
		GDNode3D.AddChild(PhysicalArea, false, Node.InternalMode.Front);

		foreach (CollisionShape3D item in CollisionShapes)
		{
			CreateAreaShape(item);
		}
	}

	private void BindPhysicalArea(bool enabled)
	{
		var area = PhysicalArea;
		if (!GodotObject.IsInstanceValid(area)) return;
		if (_proxyToPhysical.Remove(area!))
		{
			area!.AreaEntered -= AreaEntered;
			area.AreaExited -= AreaExited;
			area.BodyShapeEntered -= BodyShapeEntered;
			area.BodyShapeExited -= BodyShapeExited;
			area.TreeExiting -= ClearTerrainBodyContacts;
		}
		if (!enabled) return;
		_proxyToPhysical[area!] = this;
		area!.AreaEntered += AreaEntered;
		area.AreaExited += AreaExited;
		area.BodyShapeEntered += BodyShapeEntered;
		area.BodyShapeExited += BodyShapeExited;
		area.TreeExiting += ClearTerrainBodyContacts;
	}

	[ScriptMethod]
	public void SetCollisionLayer(int layer, bool value)
	{
		CollisionLayers = BitmapUtils.Set(CollisionLayers, layer, value);
	}

	[ScriptMethod]
	public void SetCollisionMask(int layer, bool value)
	{
		CollisionMask = BitmapUtils.Set(CollisionMask, layer, value);
	}

	[ScriptMethod]
	public bool GetCollisionLayer(int layer)
	{
		return BitmapUtils.Get(CollisionLayers, layer);
	}

	[ScriptMethod]
	public bool GetCollisionMask(int layer)
	{
		return BitmapUtils.Get(CollisionMask, layer);
	}

	[ScriptMethod]
	public Physical[] GetTouching()
	{
		EnableCanTouch();

		if (_touchContacts is not { Count: > 0 } contacts)
			return [];

		List<Physical> phys = [];

		foreach (var (physical, _) in contacts)
		{
			if (physical == null || physical.IsDeleted)
				continue;

			phys.Add(physical);
		}

		return [.. phys];
	}

	[ScriptMethod]
	public void MovePosition(Vector3 position)
	{
		Position = position;
	}

	[ScriptMethod]
	public void MoveRotation(Vector3 rotation)
	{
		Rotation = rotation;
	}

	[ScriptMethod]
	public void AddForce(Vector3 force, ForceModeEnum mode = ForceModeEnum.Force)
	{
		ApplyAddForce(force, mode);
	}

	internal virtual void ApplyAddForce(Vector3 force, ForceModeEnum mode) { throw new NotImplementedException(ClassName + " does not support this force function"); }

	[ScriptMethod]
	public void AddTorque(Vector3 force, ForceModeEnum mode = ForceModeEnum.Force)
	{
		ApplyAddTorque(force, mode);
	}

	internal virtual void ApplyAddTorque(Vector3 force, ForceModeEnum mode) { throw new NotImplementedException(ClassName + " does not support this force function"); }

	[ScriptMethod]
	public void AddForceAtPosition(Vector3 force, Vector3 position, ForceModeEnum mode = ForceModeEnum.Force)
	{
		ApplyAddForceAtPosition(force, position, mode);
	}

	internal virtual void ApplyAddForceAtPosition(Vector3 force, Vector3 position, ForceModeEnum mode) { throw new NotImplementedException(ClassName + " does not support this force function"); }

	[ScriptMethod]
	public void AddRelativeForce(Vector3 force, ForceModeEnum mode = ForceModeEnum.Force)
	{
		ApplyAddRelativeForce(force, mode);
	}

	internal virtual void ApplyAddRelativeForce(Vector3 force, ForceModeEnum mode) { throw new NotImplementedException(ClassName + " does not support this force function"); }

	[ScriptMethod]
	public void AddRelativeTorque(Vector3 torque, ForceModeEnum mode = ForceModeEnum.Force)
	{
		ApplyAddRelativeTorque(torque, mode);
	}

	internal virtual void ApplyAddRelativeTorque(Vector3 torque, ForceModeEnum mode) { throw new NotImplementedException(ClassName + " does not support this force function"); }

	[ScriptEnum("ForceMode")]
	public enum ForceModeEnum
	{
		Force,
		Acceleration,
		Impulse,
		VelocityChange
	}
}
