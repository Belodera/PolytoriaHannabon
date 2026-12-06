// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Utils;
using System;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class RigidBody : Physical
{
	internal RigidBody3D GDRigidBody = null!;
	internal PhysicsMaterial PhysicsMat = null!;

	private float _gravityScale;
	private bool _lockRotation = false;
	private float _mass;
	private float _friction;
	private float _drag;
	private float _angularDrag;
	private float _bounciness;

	[Editable, ScriptProperty, SyncVar(Unreliable = true, AllowAuthorWrite = true)]
	public override Vector3 Velocity
	{
		get
		{
			if (Anchored) return base.Velocity;
			if (VehicleWeldAssembly.TryGetLinearVelocity(this, out var velocity)) return velocity;
			return GodotObject.IsInstanceValid(GDRigidBody) ? GDRigidBody.LinearVelocity : base.Velocity;
		}
		set
		{
			if (!value.IsFinite()) return;
			// Keep the authored velocity in Physical while the solver applies
			// it to the frozen body's actual contact surfaces.
			if (Anchored)
			{
				base.Velocity = value;
				return;
			}
			if (!VehicleWeldAssembly.TrySetLinearVelocity(this, value)) GDRigidBody.LinearVelocity = value;
			EnableFastLaunchCcd(value);
			OnPropertyChanged();
		}
	}

	private void EnableFastLaunchCcd(Vector3 velocity)
	{
		if (Anchored || !CanCollide) return;
		RigidBody3D body = GetAssemblyBody();
		if (!GodotObject.IsInstanceValid(body) || body.ContinuousCd) return;
		Vector3 size = NodeSize.Abs();
		float minimumSize = Math.Min(size.X, Math.Min(size.Y, size.Z));
		int physicsHz = Engine.PhysicsTicksPerSecond;
		if (!float.IsFinite(minimumSize) || minimumSize <= 0 || physicsHz <= 0) return;
		double speedSquared = (double)velocity.X * velocity.X + (double)velocity.Y * velocity.Y
			+ (double)velocity.Z * velocity.Z;
		double threshold = (double)minimumSize * .5 * physicsHz;
		// Authored projectiles can move farther than their footprint in one
		// solver tick. Configure even while a temporary lifecycle hold freezes
		// the body, so its first released tick is protected. Slow bodies and
		// anchored scenery keep their discrete path. Double math avoids overflow.
		if (speedSquared > threshold * threshold) body.ContinuousCd = true;
	}

	protected override bool TryApplyRobloxConveyorSurfaceVelocity(Vector3 velocity)
	{
		// A frozen body can give its surface a velocity without moving the
		// body. The solver applies friction at each collision contact, so
		// perpendicular conveyors do not each force cargo's world velocity.
		if (GodotObject.IsInstanceValid(GDRigidBody) && GDRigidBody.Freeze)
			GDRigidBody.LinearVelocity = velocity;
		return true;
	}

	[Editable, ScriptProperty, SyncVar(Unreliable = true, AllowAuthorWrite = true)]
	public override Vector3 AngularVelocity
	{
		get
		{
			if (VehicleWeldAssembly.TryGetAngularVelocity(this, out var velocity)) return velocity.FlipEuler();
			return GodotObject.IsInstanceValid(GDRigidBody) ? GDRigidBody.AngularVelocity.FlipEuler() : base.AngularVelocity;
		}
		set
		{
			if (!value.IsFinite()) return;
			if (!VehicleWeldAssembly.TrySetAngularVelocity(this, value.FlipEuler())) GDRigidBody.AngularVelocity = value.FlipEuler();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(1f)]
	public float GravityScale
	{
		get => _gravityScale;
		set
		{
			if (!float.IsFinite(value)) return;
			if (_gravityScale == value)
			{
				return;
			}

			_gravityScale = value;

			GDRigidBody.GravityScale = value * 2f;

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Use GravityScale instead"), CloneIgnore, SaveIgnore]
	public bool UseGravity
	{
		get => GravityScale != 0f;
		set
		{
			if (UseGravity == value)
			{
				return;
			}

			GravityScale = value ? 1f : 0f;

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(1f)]
	public float Mass
	{
		get => _mass;
		set
		{
			if (!float.IsFinite(value)) return;
			if (_mass == value)
			{
				return;
			}

			_mass = Math.Max(value, Physical.MinMass);
			if (!VehicleWeldAssembly.UpdateMass(this, _mass))
				GDRigidBody.Mass = _mass;

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0.6f)]
	public float Friction
	{
		get => _friction;
		set
		{
			if (!float.IsFinite(value)) return;
			if (_friction == value)
			{
				return;
			}

			_friction = value;
			PhysicsMat.Friction = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0)]
	public float Drag
	{
		get => _drag;
		set
		{
			if (!float.IsFinite(value)) return;
			if (_drag == value)
			{
				return;
			}

			_drag = value;
			GDRigidBody.LinearDamp = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0)]
	public float AngularDrag
	{
		get => _angularDrag;
		set
		{
			if (!float.IsFinite(value)) return;
			if (_angularDrag == value)
			{
				return;
			}

			_angularDrag = value;
			GDRigidBody.AngularDamp = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, ScriptLegacyProperty("Elasticity"), DefaultValue(0)]
	public float Bounciness
	{
		get => _bounciness;
		set
		{
			if (!float.IsFinite(value)) return;
			if (_bounciness == value)
			{
				return;
			}

			_bounciness = value;

			PhysicsMat.Bounce = value;

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool LockRotation
	{
		get => _lockRotation;
		set
		{
			_lockRotation = value;

			GDRigidBody.LockRotation = value;

			OnPropertyChanged();
		}
	}

	public override Node CreateGDNode()
	{
		return new RigidBody3D();
	}

	public override void InitGDNode()
	{
		base.InitGDNode();
		PhysicsMat = new();
		RigidBody3D? previous = GDRigidBody;
		GDRigidBody = (RigidBody3D)GDNode;
		GDRigidBody.PhysicsMaterialOverride = PhysicsMat;
		GDRigidBody.GravityScale = 2;
		if (ReferenceEquals(previous, GDRigidBody)) return;
		if (GodotObject.IsInstanceValid(previous)) previous!.SleepingStateChanged -= OnSleepingStateChanged;
		if (!IsDetachedTerrainCopy) GDRigidBody.SleepingStateChanged += OnSleepingStateChanged;
	}

	internal void SetPrivateTerrainSleepSignal(bool isPrivate)
	{
		if (!GodotObject.IsInstanceValid(GDRigidBody)) return;
		GDRigidBody.SleepingStateChanged -= OnSleepingStateChanged;
		if (!isPrivate) GDRigidBody.SleepingStateChanged += OnSleepingStateChanged;
	}

	public override void PreDelete()
	{
		if (GodotObject.IsInstanceValid(GDRigidBody)) GDRigidBody.SleepingStateChanged -= OnSleepingStateChanged;
		base.PreDelete();
	}

	private void OnSleepingStateChanged()
	{
		if (IsDeleted) return;
		if (IsAsleep && Root != null && Root.Network != null && NetTransformAuthority == Root.Network.LocalPeerID)
		{
			UpdateNetTransformReliable();
			if (!Root.Network.IsServer) SendNetTransformUnreliable(false);
		}
		UpdatePhysicsTick();
	}

	public override void Init()
	{
		base.Init();
		Anchored = true;
		CanCollide = true;
	}

	internal override void ApplyAddForce(Vector3 force, ForceModeEnum mode = ForceModeEnum.Force)
	{
		RigidBody3D body = GetAssemblyBody();
		Vector3 offset = VehicleWeldAssembly.ApplicationOffset(GDRigidBody.GlobalPosition, body.GlobalPosition);
		if (mode == ForceModeEnum.Force)
		{
			body.ApplyForce(force, offset);
		}
		else if (mode == ForceModeEnum.Acceleration)
		{
			body.AddConstantForce(force, offset);
		}
		else if (mode == ForceModeEnum.Impulse)
		{
			body.ApplyImpulse(force, offset);
		}
		else if (mode == ForceModeEnum.VelocityChange)
		{
			Velocity += force;
		}
		else
		{
			throw new NotImplementedException(mode + " not implemented");
		}
	}

	internal override void ApplyAddTorque(Vector3 force, ForceModeEnum mode = ForceModeEnum.Force)
	{
		RigidBody3D body = GetAssemblyBody();
		if (mode == ForceModeEnum.Force)
		{
			body.ApplyTorque(force);
		}
		else if (mode == ForceModeEnum.Acceleration)
		{
			body.AddConstantTorque(force);
		}
		else if (mode == ForceModeEnum.Impulse)
		{
			body.ApplyTorqueImpulse(force);
		}
		else if (mode == ForceModeEnum.VelocityChange)
		{
			AngularVelocity += force;
		}
		else
		{
			throw new NotImplementedException(mode + " not implemented");
		}
	}

	internal override void ApplyAddForceAtPosition(Vector3 force, Vector3 position, ForceModeEnum mode = ForceModeEnum.Force)
	{
		// Godot takes an offset from the body origin, not an absolute world point.
		RigidBody3D body = GetAssemblyBody();
		Vector3 offset = VehicleWeldAssembly.ApplicationOffset(position, body.GlobalPosition);
		if (mode == ForceModeEnum.Force)
		{
			body.ApplyForce(force, offset);
		}
		else if (mode == ForceModeEnum.Acceleration)
		{
			body.AddConstantForce(force, offset);
		}
		else if (mode == ForceModeEnum.Impulse)
		{
			body.ApplyImpulse(force, offset);
		}
		else if (mode == ForceModeEnum.VelocityChange)
		{
			// Preserve the application point's torque while requesting delta-v.
			body.ApplyImpulse(force * body.Mass, offset);
		}
		else
		{
			throw new NotImplementedException(mode + " not implemented");
		}
	}

	internal override void ApplyAddRelativeForce(Vector3 force, ForceModeEnum mode = ForceModeEnum.Force)
	{
		Vector3 worldForce = VehicleWeldAssembly.RelativeToWorld(GDRigidBody.GlobalTransform.Basis, force);
		RigidBody3D body = GetAssemblyBody();
		Vector3 offset = VehicleWeldAssembly.ApplicationOffset(GDRigidBody.GlobalPosition, body.GlobalPosition);
		if (mode == ForceModeEnum.Force)
		{
			body.ApplyForce(worldForce, offset);
		}
		else if (mode == ForceModeEnum.Acceleration)
		{
			body.AddConstantForce(worldForce, offset);
		}
		else if (mode == ForceModeEnum.Impulse)
		{
			body.ApplyImpulse(worldForce, offset);
		}
		else if (mode == ForceModeEnum.VelocityChange)
		{
			body.LinearVelocity += worldForce;
		}
		else
		{
			throw new NotImplementedException(mode + " not implemented");
		}
	}

	internal override void ApplyAddRelativeTorque(Vector3 torque, ForceModeEnum mode = ForceModeEnum.Force)
	{
		Vector3 worldTorque = VehicleWeldAssembly.RelativeToWorld(GDRigidBody.GlobalTransform.Basis, torque);
		RigidBody3D body = GetAssemblyBody();

		if (mode == ForceModeEnum.Force)
		{
			body.ApplyTorque(worldTorque);
		}
		else if (mode == ForceModeEnum.Acceleration)
		{
			body.AddConstantTorque(worldTorque);
		}
		else if (mode == ForceModeEnum.Impulse)
		{
			body.ApplyTorqueImpulse(worldTorque);
		}
		else if (mode == ForceModeEnum.VelocityChange)
		{
			body.AngularVelocity += worldTorque;
		}
		else
		{
			throw new NotImplementedException(mode + " not implemented");
		}
	}

	private RigidBody3D GetAssemblyBody() =>
		VehicleWeldAssembly.ResolveOwner(this) is RigidBody root ? root.GDRigidBody : GDRigidBody;

	protected override void ApplyFreeze(bool to)
	{
		if (!GodotObject.IsInstanceValid(GDRigidBody) || GDRigidBody.Freeze == to) return;
		GDRigidBody.Freeze = to;
		if (!to) GDRigidBody.Sleeping = false;
		else if (Anchored) TryApplyRobloxConveyorSurfaceVelocity(base.Velocity);
		base.ApplyFreeze(to);
	}

	internal override bool IsAsleep => GodotObject.IsInstanceValid(GDRigidBody) && !GDRigidBody.Freeze && GDRigidBody.Sleeping;
	internal override bool IsFrozen => !GodotObject.IsInstanceValid(GDRigidBody) || GDRigidBody.Freeze;
}
