// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Weld : Instance
{
	static bool IsFiniteTransform(Transform3D value) => value.Origin.IsFinite()
		&& value.Basis.X.IsFinite() && value.Basis.Y.IsFinite() && value.Basis.Z.IsFinite();
	static readonly ConditionalWeakTable<Instance, List<WeakReference<Weld>>> _connections = new();
	static readonly ConditionalWeakTable<Instance, System.Action> _handlers = new();
	static readonly List<(Godot.PhysicsBody3D First, Godot.PhysicsBody3D Second)> _assemblyCollisionExceptions = [];
	private readonly record struct AttachmentCollision(int Count, bool AddedOwnerException, bool AddedPartException);
	private static readonly Dictionary<(CharacterBody3D Owner, RigidBody3D Part), AttachmentCollision> _attachmentCollisions = [];
	static bool _assemblyCollisionRefreshQueued;

	Instance? _part0;
	Instance? _part1;
	Transform3D _c0 = Transform3D.Identity;
	Transform3D _c1 = Transform3D.Identity;
	Transform3D _robloxTransform = Transform3D.Identity;
	bool _enabled = true;
	float _robloxBaseAngle;
	float _robloxDesiredAngle;
	float _robloxCurrentAngle;
	float _robloxMaxVelocity;
	bool _needsRebuild;
	bool _rebuildQueued;
	bool _motorPoseDirty;
	bool _legacySurfaceMotorEnabled;
	float _legacySurfaceMotorVelocity;
	int _legacySurfaceMotorInput;
	float _legacySurfaceMotorAmplitude;
	Joint3D? _joint;
	RigidBody3D? _characterAttachmentBody;
	CharacterBody3D? _characterAttachmentController;
	private bool _isControllerSeatWeld;
	[SyncVar(ServerOnly = true), CloneIgnore, SaveIgnore]
	public bool IsControllerSeatWeld
	{
		get => _isControllerSeatWeld;
		internal set
		{
			if (_isControllerSeatWeld == value) return;
			_isControllerSeatWeld = value;
			RequestRebuild();
			OnPropertyChanged();
		}
	}
	Physical? _characterAttachmentPart;

	internal void ConfigureLegacySurfaceMotor(int input, float amplitude, float velocity)
	{
		if (!float.IsFinite(velocity) || !float.IsFinite(amplitude) || input is not (12 or 13)) return;
		_legacySurfaceMotorEnabled = true;
		_legacySurfaceMotorInput = input;
		_legacySurfaceMotorAmplitude = amplitude;
		_legacySurfaceMotorVelocity = velocity;
		if (_joint is HingeJoint3D hinge) ConfigureLegacySurfaceMotor(hinge);
		RefreshPhysicsSubscription();
	}

	private void ConfigureLegacySurfaceMotor(HingeJoint3D hinge)
	{
		hinge.SetFlag(HingeJoint3D.Flag.EnableMotor, _legacySurfaceMotorEnabled);
		float speed = _legacySurfaceMotorInput == 13
			? _legacySurfaceMotorAmplitude * Mathf.Sin((float)((double)Root.UpTime * _legacySurfaceMotorVelocity))
			: _legacySurfaceMotorVelocity;
		hinge.SetParam(HingeJoint3D.Param.MotorTargetVelocity, speed);
		hinge.SetParam(HingeJoint3D.Param.MotorMaxImpulse, 100f);
	}

	internal bool IsRobloxBreakableJoint =>
		!RobloxSourceClass.EndsWith("Constraint", System.StringComparison.OrdinalIgnoreCase)
		|| RobloxSourceClass.Equals("WeldConstraint", System.StringComparison.OrdinalIgnoreCase);

	public static IEnumerable<Weld> GetWeldsFor(Instance part)
	{
		if (part == null || part.IsDeleted)
			return System.Array.Empty<Weld>();
		if (_connections.TryGetValue(part, out var list))
			return LiveWelds(list);
		return System.Array.Empty<Weld>();
	}

	private static IEnumerable<Weld> LiveWelds(List<WeakReference<Weld>> list)
	{
		list.RemoveAll(reference => !reference.TryGetTarget(out _));
		foreach (var reference in list)
			if (reference.TryGetTarget(out var weld)) yield return weld;
	}

	internal static bool TryMoveSingleAnchorAssembly(Physical part, RobloxCFrame destination)
	{
		if (part.IsDeleted || part.IsHidden || !GodotObject.IsInstanceValid(part.GDNode3D)
			|| !part.GDNode3D.IsInsideTree() || !GetWeldsFor(part).Any()) return false;

		var members = new HashSet<Physical> { part };
		var pending = new Queue<Physical>();
		pending.Enqueue(part);
		Physical? anchor = null;
		while (pending.TryDequeue(out var current))
		{
			if (current.Anchored)
			{
				// Two anchored parts are separate Roblox assemblies even when the
				// importer retains an authored joint between them.
				if (anchor != null) return false;
				anchor = current;
			}
			foreach (var joint in GetWeldsFor(current))
			{
				if (!joint.Enabled || joint.IsDeleted || joint.IsHidden || joint.IsControllerSeatWeld
					|| joint.RobloxSourceClass is not ("" or "Weld" or "ManualWeld" or "Snap" or "WeldConstraint"
						or "Glue" or "ManualSurfaceJointInstance" or "Motor" or "Motor6D"))
					continue;
				if ((joint.Part0 == current ? joint.Part1 : joint.Part0) is Physical member
					&& !member.IsDeleted && !member.IsHidden && GodotObject.IsInstanceValid(member.GDNode3D)
					&& member.GDNode3D.IsInsideTree() && members.Add(member))
					pending.Enqueue(member);
			}
		}
		if (anchor == null || members.Count < 2) return false;

		var target = destination.ToGodot();
		if (!IsFiniteTransform(target)) return false;
		var offset = target * GetRigidTransform(part.GDNode3D.GlobalTransform).AffineInverse();
		// Snapshot poses before moving the anchor. Native per-body updates
		// can notify observers or update descendants immediately.
		var poses = members.Select(member => (Member: member,
			Pose: member == part ? target : offset * GetRigidTransform(member.GDNode3D.GlobalTransform))).ToArray();
		foreach (var (member, pose) in poses)
			if (!member.IsDeleted && !member.IsHidden && GodotObject.IsInstanceValid(member.GDNode3D)
				&& member.GDNode3D.IsInsideTree())
				member.RobloxCFrame = RobloxCFrame.FromGodot(pose);
		return true;
	}

	[Editable, ScriptProperty]
	public Instance? Part0
	{
		get => _part0;
		set
		{
			if (_part0 == value) return;
			if (value != null && value == _part1) return;
			Unregister(_part0);
			_part0 = value;
			Register(_part0);
			OnPropertyChanged();
			RequestRebuild();
		}
	}

	[Editable, ScriptProperty]
	public Instance? Part1
	{
		get => _part1;
		set
		{
			if (_part1 == value) return;
			if (value != null && value == _part0) return;
			Unregister(_part1);
			_part1 = value;
			Register(_part1);
			OnPropertyChanged();
			RequestRebuild();
		}
	}

	[Editable, SyncVar]
	public Transform3D C0
	{
		get => _c0;
		set
		{
			if (!IsFiniteTransform(value)) return;
			if (_c0 == value) return;
			_c0 = value;
			OnPropertyChanged();
			RequestRebuild();
		}
	}

	[ScriptLegacyProperty("C0")]
	public RobloxCFrame RobloxC0
	{
		get => RobloxCFrame.FromGodot(C0);
		set => C0 = value.ToGodot();
	}

	[Editable, SyncVar]
	public Transform3D C1
	{
		get => _c1;
		set
		{
			if (!IsFiniteTransform(value)) return;
			if (_c1 == value) return;
			_c1 = value;
			OnPropertyChanged();
			RequestRebuild();
		}
	}

	[ScriptLegacyProperty("C1")]
	public RobloxCFrame RobloxC1
	{
		get => RobloxCFrame.FromGodot(C1);
		set => C1 = value.ToGodot();
	}

	/// <summary>Animated Motor6D offset, composed after C0 like Roblox.</summary>
	[ScriptLegacyProperty("Transform")]
	public RobloxCFrame RobloxTransform
	{
		get => RobloxCFrame.FromGodot(_robloxTransform);
		set => RobloxTransformNative = value.ToGodot();
	}

	[Editable, SyncVar]
	public Transform3D RobloxTransformNative
	{
		get => _robloxTransform;
		set
		{
			if (!IsFiniteTransform(value)) return;
			if (_robloxTransform == value) return;
			_robloxTransform = value;
			OnPropertyChanged();
			if (_joint != null)
				_motorPoseDirty = true;
			else if (!GodotObject.IsInstanceValid(_characterAttachmentBody)
				&& !IsControllerSeatWeld && !(_part0 is RobloxCharacterPart && _part1 is RobloxCharacterPart))
				RequestRebuild();
			RefreshPhysicsSubscription();
		}
	}

	[Editable, ScriptProperty, DefaultValue(true)]
	public bool Enabled
	{
		get => _enabled;
		set
		{
			if (_enabled == value) return;
			_enabled = value;
			OnPropertyChanged();
			RequestRebuild();
		}
	}

	[Editable, ScriptLegacyProperty("BaseAngle")]
	public float RobloxBaseAngle
	{
		get => _robloxBaseAngle;
		set
		{
			if (!float.IsFinite(value)) return;
			_robloxBaseAngle = value;
            RobloxTransformNative = LegacyAngleTransform(value);
			OnPropertyChanged();
		}
	}

	[ScriptLegacyProperty("CurrentAngle")]
	public float RobloxCurrentAngle => _robloxCurrentAngle;

	[Editable, ScriptLegacyProperty("DesiredAngle")]
	public float RobloxDesiredAngle
	{
		get => _robloxDesiredAngle;
		set { if (!float.IsFinite(value)) return; _robloxDesiredAngle = value; RefreshPhysicsSubscription(); OnPropertyChanged(); }
	}

	[Editable, ScriptLegacyProperty("MaxVelocity")]
	public float RobloxMaxVelocity
	{
		get => _robloxMaxVelocity;
		set { if (!float.IsFinite(value)) return; _robloxMaxVelocity = Mathf.Max(0, value); RefreshPhysicsSubscription(); OnPropertyChanged(); }
	}
	[ScriptLegacyMethod("SetDesiredAngle")]
	public void RobloxSetDesiredAngle(float angle) => RobloxDesiredAngle = angle;

	private void RefreshPhysicsSubscription()
	{
		SetPhysicsProcess(_enabled && !IsHidden && (_characterAttachmentBody != null
			|| _motorPoseDirty
			|| (_legacySurfaceMotorEnabled && _legacySurfaceMotorInput == 13 && _joint is HingeJoint3D)
            || (_robloxMaxVelocity > 0 && !Mathf.IsEqualApprox(_robloxCurrentAngle, _robloxDesiredAngle))));
	}

	public override void PhysicsProcess(double delta)
	{
		if (_characterAttachmentBody != null) ApplyCharacterAttachment();
		if (_legacySurfaceMotorEnabled && _legacySurfaceMotorInput == 13 && double.IsFinite(delta) && delta > 0)
		{
			if (_joint is HingeJoint3D motor) ConfigureLegacySurfaceMotor(motor);
		}
        if (Enabled && _robloxMaxVelocity > 0 && double.IsFinite(delta) && delta > 0
            && !Mathf.IsEqualApprox(_robloxCurrentAngle, _robloxDesiredAngle))
		{
            // Roblox legacy motor speed is radians per 1/60-second frame.
            float step = _robloxMaxVelocity * 60f * (float)delta;
			_robloxCurrentAngle = Mathf.MoveToward(_robloxCurrentAngle, _robloxDesiredAngle, step);
            RobloxTransformNative = LegacyAngleTransform(_robloxBaseAngle + _robloxCurrentAngle);
		}
		if (_motorPoseDirty) ApplyMotorPose();
		RefreshPhysicsSubscription();
		base.PhysicsProcess(delta);
	}

    private Transform3D LegacyAngleTransform(float angle)
    {
        Basis basis = RobloxSourceClass == "Motor6D"
            ? RobloxCFrame.Angles(0, 0, angle).ToGodot().Basis
            : new Basis(Vector3.Up, angle);
        return new Transform3D(basis, _robloxTransform.Origin);
    }

	private void ApplyMotorPose()
	{
		_motorPoseDirty = false;
		if (!_enabled || _part0 is not Dynamic dyn0 || _part1 is not Dynamic dyn1 || _joint is not Generic6DofJoint3D motorJoint ||
			!GodotObject.IsInstanceValid(motorJoint)) return;
		Node3D node0 = dyn0.GDNode3D;
		Node3D node1 = dyn1.GDNode3D;
		if (node0 == null || node1 == null || !node0.IsInsideTree() || !node1.IsInsideTree()) return;
		ApplyJointPose(dyn0, dyn1, out Transform3D part0Transform, out Transform3D part1Transform);
		Transform3D anchor = GetConstraintAnchor(part0Transform, part1Transform);
		motorJoint.GlobalTransform = anchor;
		// Joint3D does not rebuild its physics frames when its Node3D transform
		// changes. Update the constraint itself or the solver pulls an animated
		// part back to the previous motor pose on the next physics step.
		PhysicsServer3D.JointMakeGeneric6Dof(motorJoint.GetRid(),
			((PhysicsBody3D)node0).GetRid(), part0Transform.AffineInverse() * anchor,
			((PhysicsBody3D)node1).GetRid(), part1Transform.AffineInverse() * anchor);
		ConfigureLockedAxes();
		PhysicsServer3D.JointDisableCollisionsBetweenBodies(motorJoint.GetRid(), true);
	}

	[ScriptMethod]
	public void Break()
	{
		Enabled = false;
		Part0 = null;
		Part1 = null;
	}

	public override void EnterTree()
	{
		base.EnterTree();

		if (_part0 == null && Parent is Physical)
		{
			Part0 = Parent;
		}

		if (_needsRebuild)
		{
			RequestRebuild();
		}
		RefreshPhysicsSubscription();
	}

	public override void ExitTree()
	{
		QueueAssemblyCollisionRefresh();
		DestroyJoint();
		SetPhysicsProcess(false);
		_needsRebuild = true;
		base.ExitTree();
	}

	public override void HiddenChanged(bool to)
	{
		base.HiddenChanged(to);
		RequestRebuild();
	}

	public override void PreDelete()
	{
		AnchoredWeldAssembly.Invalidate(this);
		VehicleWeldAssembly.Invalidate(this);
		DestroyJoint();
		Unregister(_part0);
		Unregister(_part1);
		QueueAssemblyCollisionRefresh();
		base.PreDelete();
	}


	void Register(Instance? part)
	{
		if (part == null || part.IsDeleted) return;
		if (!_connections.TryGetValue(part, out var list))
		{
			list = new List<WeakReference<Weld>>();
			_connections.Add(part, list);
			System.Action handler = CreateEndpointDeletedHandler(part);
			part.Deleted += handler;
			_handlers.Add(part, handler);
		}
		if (!LiveWelds(list).Any(weld => ReferenceEquals(weld, this)))
			list.Add(new WeakReference<Weld>(this));
	}

	// Construct outside the instance method so the endpoint cannot retain this
	// weld through a shared compiler-generated closure.
	private static System.Action CreateEndpointDeletedHandler(Instance part) => () => OnPartDeleted(part);

	void Unregister(Instance? part)
	{
		if (part == null) return;
		if (_connections.TryGetValue(part, out var list))
		{
			list.RemoveAll(reference => !reference.TryGetTarget(out var weld) || ReferenceEquals(weld, this));
			if (list.Count == 0)
			{
				_connections.Remove(part);
				if (_handlers.TryGetValue(part, out var handler))
				{
					part.Deleted -= handler;
					_handlers.Remove(part);
				}
			}
		}
	}

	static void OnPartDeleted(Instance part)
	{
		QueueAssemblyCollisionRefresh();
		if (_handlers.TryGetValue(part, out var handler))
		{
			part.Deleted -= handler;
			_handlers.Remove(part);
		}

		if (_connections.TryGetValue(part, out var list))
		{
			foreach (var weld in LiveWelds(list).ToArray())
			{
				VehicleWeldAssembly.Invalidate(weld);
				var other = weld._part0 == part ? weld._part1 : weld._part0;
				if (other != null && _connections.TryGetValue(other, out var otherList))
				{
					otherList.RemoveAll(reference => !reference.TryGetTarget(out var target) || ReferenceEquals(target, weld));
					if (otherList.Count == 0)
					{
						_connections.Remove(other);
						if (_handlers.TryGetValue(other, out var otherHandler))
						{
							other.Deleted -= otherHandler;
							_handlers.Remove(other);
						}
					}
				}

				weld._enabled = false;
				weld._part0 = null;
				weld._part1 = null;
				weld.DestroyJoint();
			}
			_connections.Remove(part);
		}
	}

	internal void RefreshNativeJoint() => RequestRebuild();
	internal void RefreshAssemblyJoint() => RequestRebuild(false);

	void RequestRebuild(bool invalidateAssembly = true)
	{
		_needsRebuild = true;
		RefreshPhysicsSubscription();
		bool canSchedule = !IsDeleted && !IsDetachedTerrainCopy && GodotObject.IsInstanceValid(GDNode);
		if (invalidateAssembly)
		{
			// Queue the graph pass before invalidation enqueues follower rebuilds.
			// Arena clones mount entire anchored components together.
			if (canSchedule) QueueAssemblyCollisionRefresh();
			AnchoredWeldAssembly.Invalidate(this);
			VehicleWeldAssembly.Invalidate(this);
		}
		if (!canSchedule || _rebuildQueued) return;
		_rebuildQueued = true;
		// Part references and C0/C1 arrive independently during load/clone. Build
		// once after those writes and after a reattached ancestor enters the tree.
		var pending = new WeakReference<Weld>(this);
		Callable.From(() =>
		{
			if (!pending.TryGetTarget(out var weld)) return;
			weld._rebuildQueued = false;
			if (!weld.IsDeleted && !weld.IsDetachedTerrainCopy && weld._needsRebuild
				&& GodotObject.IsInstanceValid(weld.GDNode) && weld.GDNode.IsInsideTree())
				weld.RebuildJoint();
		}).CallDeferred();
	}

	void RebuildJoint()
	{
		_needsRebuild = false;
		DestroyJoint();

		if (!_enabled) return;
		if (_part0 == null || _part1 == null) return;
		if (_part0 == _part1) return;
		if (_part0.IsDeleted || _part1.IsDeleted) return;
		// Stored map/armor templates retain their logical joint graph without
		// allocating thousands of live physics constraints. Visibility changes
		// rebuild the same joints after a clone enters the playable hierarchy.
		if (IsHidden || _part0.IsHidden || _part1.IsHidden) return;
		// NPC seating already follows the seat. This logical weld is exposed
		// to scripts and peers, while the vehicle remains the moving body.
		if (IsControllerSeatWeld) return;
		if (AnchoredWeldAssembly.Same(_part0,_part1)) return;
		if (TryBindCharacterAttachment()) return;
		if (_part0 is not Dynamic dyn0 || _part1 is not Dynamic dyn1) return;

		Node3D node0 = dyn0.GDNode3D;
		Node3D node1 = dyn1.GDNode3D;

		if (node0 == null || node1 == null) return;
		if (!node0.IsInsideTree() || !node1.IsInsideTree())
		{
			_needsRebuild = true;
			return;
		}

		if (node0 is not PhysicsBody3D body0 || node1 is not PhysicsBody3D body1) return;
		// Roblox retains the Weld instance and both frames even when both
		// endpoints are anchored, but neither body can move. Allocating a native
		// constraint for that inert pair only adds endpoint signal subscriptions
		// and solver work. Physical.Anchored re-queues us if either end unanchors.
		if (dyn0 is Physical { Anchored: true } && dyn1 is Physical { Anchored: true }) return;
		// Joint3D connects to each endpoint's tree_exiting signal. Two model
		// instances can still resolve to the same native body during import;
		// assigning it twice corrupts that signal connection.
		if (body0 == body1 || body0.IsQueuedForDeletion() || body1.IsQueuedForDeletion()) return;
		if (VehicleWeldAssembly.Same(_part0, _part1)) return;

		ApplyJointPose(dyn0, dyn1, out Transform3D part0Transform, out Transform3D part1Transform);

		// Applying a joint pose can synchronously notify scripts and rebuild an
		// assembly. Only bind the endpoints if the same joint is still live.
		if (IsDeleted || !_enabled || !ReferenceEquals(_part0, dyn0) || !ReferenceEquals(_part1, dyn1)
			|| dyn0.IsDeleted || dyn1.IsDeleted || !GodotObject.IsInstanceValid(GDNode) || !GDNode.IsInsideTree()) return;
		PhysicsBody3D? liveBody0 = ResolveLiveJointBody(dyn0, body0);
		PhysicsBody3D? liveBody1 = ResolveLiveJointBody(dyn1, body1);
		if (liveBody0 == null || liveBody1 == null || liveBody0 == liveBody1) return;
		CreateNativeJoint(liveBody0, liveBody1, part0Transform, part1Transform);
		_motorPoseDirty = false;
		RefreshPhysicsSubscription();
	}

	// Roblox body-part facades share a native controller rather than owning a
	// separate rigid body. A rigid cosmetic welded to one must follow that
	// controller without creating a second competing character physics body.
	bool TryBindCharacterAttachment()
	{
		var limb = _part0 as RobloxCharacterPart ?? _part1 as RobloxCharacterPart;
		if (limb == null) return false;
		var attached = (limb == _part0 ? _part1 : _part0) as Physical;
		if (attached?.GDNode3D is not RigidBody3D body || !body.IsInsideTree()) return false;
		_characterAttachmentBody = body;
		_characterAttachmentPart = attached;
		body.Freeze = true;
		if (limb.Controller?.CharBody3D is { } owner && GodotObject.IsInstanceValid(owner))
			BindCharacterAttachmentCollision(owner, body);
		RefreshPhysicsSubscription();
		ApplyCharacterAttachment();
		return true;
	}

	private void BindCharacterAttachmentCollision(CharacterBody3D owner, RigidBody3D part)
	{
		_characterAttachmentController = owner;
		var pair = (owner, part);
		if (_attachmentCollisions.TryGetValue(pair, out var existing))
		{
			_attachmentCollisions[pair] = existing with { Count = existing.Count + 1 };
			return;
		}
		// A facade weld replaces the native joint. Preserve its normal
		// collision isolation so a rigid helmet cannot shove its own capsule.
		bool addedOwner = !owner.GetCollisionExceptions().Contains(part);
		bool addedPart = !part.GetCollisionExceptions().Contains(owner);
		if (addedOwner) owner.AddCollisionExceptionWith(part);
		if (addedPart) part.AddCollisionExceptionWith(owner);
		_attachmentCollisions.Add(pair, new AttachmentCollision(1, addedOwner, addedPart));
	}

	private void ReleaseCharacterAttachmentCollision(RigidBody3D part)
	{
		var owner = _characterAttachmentController;
		_characterAttachmentController = null;
		if (owner == null || !_attachmentCollisions.TryGetValue((owner, part), out var existing)) return;
		if (existing.Count > 1)
		{
			_attachmentCollisions[(owner, part)] = existing with { Count = existing.Count - 1 };
			return;
		}
		_attachmentCollisions.Remove((owner, part));
		if (!GodotObject.IsInstanceValid(owner) || !GodotObject.IsInstanceValid(part)) return;
		if (existing.AddedOwnerException) owner.RemoveCollisionExceptionWith(part);
		if (existing.AddedPartException) part.RemoveCollisionExceptionWith(owner);
	}

	void ApplyCharacterAttachment()
	{
		if (!_enabled || _part0 == null || _part1 == null || _part0.IsDeleted || _part1.IsDeleted) return;
		var limb = _part0 as RobloxCharacterPart ?? _part1 as RobloxCharacterPart;
		var attached = (_part0 is RobloxCharacterPart ? _part1 : _part0) as Physical;
		if (limb?.Controller == null || attached == null || attached.GDNode3D is not RigidBody3D body || !body.IsInsideTree()) return;
		var pose = limb.CFrame.ToGodot();
		var offset = _c0 * _robloxTransform;
		SetRigidPose(attached, _part0 == limb ? pose * offset * _c1.AffineInverse()
			: pose * _c1 * offset.AffineInverse());
		body.LinearVelocity = Vector3.Zero;
		body.AngularVelocity = Vector3.Zero;
		body.Freeze = true;
	}

	private static PhysicsBody3D? ResolveLiveJointBody(Instance endpoint, PhysicsBody3D fallback)
	{
		PhysicsBody3D? body = VehicleWeldAssembly.ResolveBody(endpoint);
		if (IsLiveJointBody(body)) return body;
		return IsLiveJointBody(fallback) ? fallback : null;
	}

	private static bool IsLiveJointBody(PhysicsBody3D? body) => body != null
		&& GodotObject.IsInstanceValid(body) && body.IsInsideTree() && !body.IsQueuedForDeletion();

	void CreateNativeJoint(PhysicsBody3D body0, PhysicsBody3D body1, Transform3D pose0, Transform3D pose1)
	{
		bool hinge = RobloxSourceClass == "Rotate";
		_joint = hinge ? new HingeJoint3D() : new Generic6DofJoint3D();
		// Position and configure the node before assigning either endpoint:
		// assigning paths before parenting creates the native joint at the
		// default transform. A later GlobalTransform write does not update it.
		GDNode.AddChild(_joint);
		_joint.GlobalTransform = hinge ? pose0 * _c0 : GetConstraintAnchor(pose0, pose1);
		if (!hinge) ConfigureLockedAxes();
		_joint.NodeA = body0.GetPath();
		_joint.NodeB = body1.GetPath();
		if (_legacySurfaceMotorEnabled && _joint is HingeJoint3D motor) ConfigureLegacySurfaceMotor(motor);
	}

	void ApplyJointPose(Dynamic dyn0, Dynamic dyn1, out Transform3D pose0, out Transform3D pose1)
	{
		pose0 = GetRigidTransform(dyn0.GDNode3D.GlobalTransform);
		pose1 = GetRigidTransform(dyn1.GDNode3D.GlobalTransform);
		TryAutoComputeC0(pose0, pose1);
		Transform3D effectiveC0 = _c0 * _robloxTransform;
		if (dyn1 is Physical { Anchored: true } && dyn0 is not Physical { Anchored: true })
		{
			pose0 = pose1 * _c1 * effectiveC0.AffineInverse();
			SetRigidPose(dyn0, pose0);
		}
		else
		{
			pose1 = pose0 * effectiveC0 * _c1.AffineInverse();
			SetRigidPose(dyn1, pose1);
		}
	}

	static void SetRigidPose(Dynamic part, Transform3D pose)
	{
		Basis basis = pose.Basis.Orthonormalized();
		Vector3 size = part.NodeSize;
		part.SetGlobalTransform(new Transform3D(new Basis(
			basis.X * size.X, basis.Y * size.Y, basis.Z * size.Z), pose.Origin));
	}

	void ConfigureLockedAxes()
	{
		LockLinearAxis("linear_limit_x");
		LockLinearAxis("linear_limit_y");
		LockLinearAxis("linear_limit_z");
		LockAngularAxis("angular_limit_x");
		LockAngularAxis("angular_limit_y");
		LockAngularAxis("angular_limit_z");
	}

	static void QueueAssemblyCollisionRefresh()
	{
		if (_assemblyCollisionRefreshQueued) return;
		_assemblyCollisionRefreshQueued = true;
		Callable.From(RefreshAssemblyCollisionExceptions).CallDeferred();
	}

	internal static void RequestVehicleAssemblyRefresh() => QueueAssemblyCollisionRefresh();

	static void RefreshAssemblyCollisionExceptions()
	{
		_assemblyCollisionRefreshQueued = false;
		// Each edge occurs under both endpoints. Filter private templates before
		// either assembly traversal or native body/exception calls: a stored map
		// retains its logical graph but has no live collision assembly. Cloning
		// or moving it into Workspace already queues the visibility rebuild.
		Weld[] liveWelds = _connections.SelectMany(entry => LiveWelds(entry.Value))
			.Where(w => !w.IsHidden && w._enabled && w._part0 != null && w._part1 != null
				&& GodotObject.IsInstanceValid(w.GDNode) && w.GDNode.IsInsideTree()
				&& !w.IsDetachedTerrainCopy && !w._part0.IsDetachedTerrainCopy && !w._part1.IsDetachedTerrainCopy
				&& !w._part0.IsHidden && !w._part1.IsHidden
				&& !w.IsDeleted && !w._part0.IsDeleted && !w._part1.IsDeleted)
			.Distinct<Weld>(ReferenceEqualityComparer.Instance).ToArray();
		// WeldConstraint and native Weld capture their placement from the two
		// bodies when neither joint frame is authored. Assembly planning needs
		// that same separation even when it can elide the solver constraint.
		foreach (Weld weld in liveWelds) weld.CaptureAssemblyRestFrame();
		AnchoredWeldAssembly.Refresh(liveWelds);
		VehicleWeldAssembly.Refresh(liveWelds);
		foreach (var pair in _assemblyCollisionExceptions)
		{
			if (GodotObject.IsInstanceValid(pair.First) && GodotObject.IsInstanceValid(pair.Second))
				pair.First.RemoveCollisionExceptionWith(pair.Second);
		}
		_assemblyCollisionExceptions.Clear();

		// A joint suppresses collision for its two endpoints only. Multi-part
		// Roblox assemblies commonly contain overlapping authored pieces, so
		// suppress collisions across the whole small dynamic weld component.
		// Bound the pair list: large map assemblies keep their normal collision
		// behavior and cannot create an unbounded quadratic allocation here.
		Dictionary<Instance, Instance> parents = new(ReferenceEqualityComparer.Instance);
		Instance Find(Instance item)
		{
			if (!parents.TryGetValue(item, out Instance? parent))
			{
				parents[item] = item;
				return item;
			}
			if (parent == item) return item;
			Instance root = Find(parent);
			parents[item] = root;
			return root;
		}
		void Union(Instance first, Instance second)
		{
			Instance firstRoot = Find(first), secondRoot = Find(second);
			if (firstRoot != secondRoot) parents[secondRoot] = firstRoot;
		}
		foreach (Weld weld in liveWelds)
		{
			if (weld._part0 is not Dynamic part || part is Physical { Anchored: true }
				|| weld._part1 is not Dynamic other || other is Physical { Anchored: true }) continue;
			Union(part, other);
		}

		Dictionary<Instance, List<Godot.PhysicsBody3D>> groups = new(ReferenceEqualityComparer.Instance);
		HashSet<PhysicsBody3D> staticFollowers = [];
		foreach (Instance part in parents.Keys)
		{
			if (part is not Dynamic dynamicPart || dynamicPart.GDNode3D is not Godot.PhysicsBody3D
				) continue;
			Godot.PhysicsBody3D body = VehicleWeldAssembly.ResolveBody(part);
			if (!GodotObject.IsInstanceValid(body) || body.IsQueuedForDeletion()) continue;
			if (part is Physical physical && AnchoredWeldAssembly.IsFollower(physical)
				&& ReferenceEquals(body, dynamicPart.GDNode3D)
				&& body is RigidBody3D { Freeze: true, FreezeMode: RigidBody3D.FreezeModeEnum.Static })
				staticFollowers.Add(body);
			Instance root = Find(part);
			if (!groups.TryGetValue(root, out var members)) groups[root] = members = [];
			if (!members.Contains(body)) members.Add(body);
		}
		foreach (var members in groups.Values)
		{
			if (members.Count < 3 || members.Count > 128 || members.All(staticFollowers.Contains)) continue;
			for (int i = 0; i < members.Count; i++)
			for (int j = i + 1; j < members.Count; j++)
			{
				// Anchored followers keep their colliders for players and loose
				// bodies. Two static followers cannot collide with each other.
				if (staticFollowers.Contains(members[i]) && staticFollowers.Contains(members[j])) continue;
				members[i].AddCollisionExceptionWith(members[j]);
				_assemblyCollisionExceptions.Add((members[i], members[j]));
			}
		}
	}

	void CaptureAssemblyRestFrame()
	{
		if (!_needsRebuild || IsControllerSeatWeld || !HasImplicitRestFrame()
			|| _part0 is not Physical first || _part1 is not Physical second
			|| ReferenceEquals(first, second) || first.Anchored && second.Anchored
			|| !GodotObject.IsInstanceValid(first.GDNode3D) || !first.GDNode3D.IsInsideTree()
			|| !GodotObject.IsInstanceValid(second.GDNode3D) || !second.GDNode3D.IsInsideTree()) return;
		TryAutoComputeC0(GetRigidTransform(first.GDNode3D.GlobalTransform), GetRigidTransform(second.GDNode3D.GlobalTransform));
	}

	bool HasImplicitRestFrame()
		=> (string.IsNullOrEmpty(RobloxSourceClass) || RobloxSourceClass == "WeldConstraint")
			&& _c0 == Transform3D.Identity && _c1 == Transform3D.Identity;

	void TryAutoComputeC0(Transform3D part0Transform, Transform3D part1Transform)
	{
		// Classic Weld/Motor6D identity frames are meaningful: they align the
		// two part origins. Only WeldConstraint (and native Polytoria Welds)
		// captures the existing separation automatically.
		if (HasImplicitRestFrame())
		{
			Transform3D restFrame = part0Transform.AffineInverse() * part1Transform;
			if (restFrame == _c0) return;
			_c0 = restFrame;
			OnPropertyChanged("C0");
		}
	}

	internal static Transform3D GetRigidTransform(Transform3D transform)
		=> new(transform.Basis.Orthonormalized(), transform.Origin);

	internal static Transform3D GetConstraintAnchor(Transform3D part0Transform, Transform3D part1Transform)
	{
		Transform3D rigidPart0 = GetRigidTransform(part0Transform);
		Transform3D rigidPart1 = GetRigidTransform(part1Transform);
		// The fixed joint uses one world pivot for both bodies. Centering that
		// pivot between the bodies bounds the lever arm on each endpoint and
		// avoids the long torques from legacy inverse-world C0/C1 frames.
		return new Transform3D(rigidPart0.Basis, rigidPart0.Origin.Lerp(rigidPart1.Origin, 0.5f));
	}

	void LockLinearAxis(string axis)
	{
		if (_joint is not Generic6DofJoint3D generic) return;
		generic.Set($"{axis}/enabled", true);
		generic.Set($"{axis}/lower_distance", 0f);
		generic.Set($"{axis}/upper_distance", 0f);
	}

	void LockAngularAxis(string axis)
	{
		if (_joint is not Generic6DofJoint3D generic) return;
		generic.Set($"{axis}/enabled", true);
		generic.Set($"{axis}/lower_angle", 0f);
		generic.Set($"{axis}/upper_angle", 0f);
	}

	void DestroyJoint()
	{
		_motorPoseDirty = false;
		if (_characterAttachmentBody is { } attachment)
		{
			ReleaseCharacterAttachmentCollision(attachment);
			if (_characterAttachmentPart is { IsDeleted: false }) _characterAttachmentPart.UpdateFreeze();
			_characterAttachmentBody = null;
			_characterAttachmentPart = null;
		}
		if (_joint != null)
		{
			if (Node.IsInstanceValid(_joint))
			{
				// QueueFree runs at frame end. Clear the constraint now so a rebuilt
				// weld cannot briefly solve both its old and new frames.
				// Also release Joint3D's endpoint subscriptions and collision exception
				// before replacement. Its deferred exit must not remove the new joint's
				// exception for the same pair of bodies.
				_joint.NodeA = new NodePath();
				_joint.NodeB = new NodePath();
				PhysicsServer3D.JointClear(_joint.GetRid());
				_joint.QueueFree();
			}

			_joint = null;
		}
		RefreshPhysicsSubscription();
	}
}
