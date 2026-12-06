// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Scripting.Datatypes;
using Polytoria.Utils;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class BodyRotation : Instance
{
	private Quaternion _targetQuaternion = Quaternion.Identity;
	private float _force = 0;
	private float _acceptanceAngle = 5;
	private float _robloxP = 3000;
	private float _robloxD = 500;
	private Vector3 _robloxMaxTorque = Vector3.One * 400000;
	private bool _robloxControllerEnabled;
	private NPC? _characterTarget;
	private Vector3 _characterAngularVelocity;

	[Editable]
	public Transform3D RobloxCFrameTransform
	{
		get => new(new Basis(_targetQuaternion), Vector3.Zero);
		set
		{
			if (!value.Origin.IsFinite() || !value.Basis.X.IsFinite() || !value.Basis.Y.IsFinite() || !value.Basis.Z.IsFinite()) return;
			Quaternion rotation = value.Basis.GetRotationQuaternion();
			float lengthSquared = rotation.LengthSquared();
			if (!float.IsFinite(lengthSquared) || lengthSquared < 0.000001f) return;
			_targetQuaternion = rotation.Normalized(); _robloxControllerEnabled = true; OnPropertyChanged();
		}
	}
	[ScriptLegacyProperty("CFrame")]
	public RobloxCFrame RobloxCFrame
	{
		get => RobloxCFrame.FromGodot(RobloxCFrameTransform);
		set => RobloxCFrameTransform = value.ToGodot();
	}
	[Editable, ScriptLegacyProperty("P")]
	public float RobloxP { get => _robloxP; set { if (!float.IsFinite(value)) return; _robloxP = Mathf.Max(0, value); _robloxControllerEnabled = true; OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("D")]
	public float RobloxD { get => _robloxD; set { if (!float.IsFinite(value)) return; _robloxD = Mathf.Max(0, value); _robloxControllerEnabled = true; OnPropertyChanged(); } }
	[Editable]
	public Vector3 RobloxMaxTorqueNative { get => _robloxMaxTorque; set { _robloxMaxTorque = RobloxBodyMoverTarget.Limits(value, _robloxMaxTorque); _robloxControllerEnabled = true; OnPropertyChanged(); } }
	[ScriptLegacyProperty("MaxTorque")]
	public PTVector3 RobloxMaxTorque { get => PTVector3.FromGDClass(_robloxMaxTorque); set => RobloxMaxTorqueNative = value.vector.Abs(); }

	[Editable, ScriptProperty]
	public Vector3 TargetRotation
	{
		get => _targetQuaternion.GetEuler().RadToDeg();
		set
		{
			if (!value.IsFinite()) return;
			_targetQuaternion = Quaternion.FromEuler(value.DegToRad());
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0)]
	public float Force
	{
		get => _force;
		set
		{
			_force = float.IsFinite(value) ? Mathf.Max(0, value) : 0;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(5)]
	public float AcceptanceAngle
	{
		get => _acceptanceAngle;
		set
		{
			_acceptanceAngle = float.IsFinite(value) ? Mathf.Max(0, value) : 0;
			OnPropertyChanged();
		}
	}

	public override void Init()
	{
		SetPhysicsProcess(true);
		base.Init();
	}

	public override void PhysicsProcess(double delta)
	{
		NPC? character = RobloxBodyMoverTarget.Resolve(Parent) as NPC;
		if (!ReferenceEquals(character, _characterTarget))
		{
			_characterTarget = character;
			_characterAngularVelocity = Vector3.Zero;
		}
		if (_robloxControllerEnabled && character != null && !character.Anchored && double.IsFinite(delta) && delta > 0)
		{
			Quaternion error = _targetQuaternion * character.GDNode3D.GlobalBasis.Orthonormalized().GetRotationQuaternion().Inverse();
			if (error.W < 0) error = -error;
			Basis inverseInertia = RobloxBodyMoverTarget.CharacterInverseInertia(character);
			Vector3 torque = ComputeRobloxTorque(HannabonRotationMath.RotationVector(error), _characterAngularVelocity,
				inverseInertia, _robloxP, _robloxD, _robloxMaxTorque, (float)delta);
			_characterAngularVelocity += inverseInertia * torque * (float)delta;
			RobloxBodyMoverTarget.RotateCharacter(character, _characterAngularVelocity, (float)delta);
		}
		if (Parent != null && (Parent is Physical part ? VehicleWeldAssembly.ResolveBody(part) : Parent.GDNode) is RigidBody3D rigid3D)
		{
			Quaternion error = _targetQuaternion * ((Node3D)Parent.GDNode).GlobalBasis.Orthonormalized().GetRotationQuaternion().Inverse();

			if (error.W < 0)
			{
				error = -error;
			}

			Vector3 rotation = HannabonRotationMath.RotationVector(error);
			float angle = rotation.Length();

			if (_robloxControllerEnabled)
			{
				Vector3 torque = ComputeRobloxTorque(rotation, rigid3D.AngularVelocity,
					rigid3D.GetInverseInertiaTensor(), _robloxP, _robloxD, _robloxMaxTorque, (float)delta);
				rigid3D.ApplyTorque(torque);
			}
			else if (angle > Mathf.DegToRad(AcceptanceAngle))
			{
				Vector3 targetAngularVelocity = rotation * (Mathf.Min(angle * Force, Force) / angle);
				if (!rigid3D.AngularVelocity.IsEqualApprox(targetAngularVelocity)) rigid3D.AngularVelocity = targetAngularVelocity;
			}
			else if (!rigid3D.AngularVelocity.IsZeroApprox())
			{
				rigid3D.AngularVelocity = Vector3.Zero;
			}
		}
		base.PhysicsProcess(delta);
	}

	internal static Vector3 ComputeRobloxTorque(Vector3 error, Vector3 velocity, Basis inverseInertia,
		float p, float d, Vector3 maxTorque, float delta)
	{
		if (delta <= 0 || !float.IsFinite(delta) || !float.IsFinite(p) || !float.IsFinite(d)
			|| !error.IsFinite() || !velocity.IsFinite() || !inverseInertia.IsFinite()) return Vector3.Zero;
		// MaxTorque selects WORLD axes. In particular, (x,0,z) must leave yaw
		// free even when the car is pitched or rolled.
		Vector3 mask = new(maxTorque.X > 0 ? 1 : 0, maxTorque.Y > 0 ? 1 : 0, maxTorque.Z > 0 ? 1 : 0);
		// Backward-Euler PD: account for the angular velocity that this torque
		// will produce. Explicit -D*omega with legacy D=500 on a small native
		// body alternates huge torques at ordinary frame times.
		float damping = d + p * delta;
		float gain = damping * delta;
		Basis response = new(Vector3.Right + inverseInertia.X * mask * gain,
			Vector3.Up + inverseInertia.Y * mask * gain,
			Vector3.Back + inverseInertia.Z * mask * gain);
		Vector3 torque = response.Inverse() * ((error * p - velocity * damping) * mask);
		if (!torque.IsFinite()) return Vector3.Zero;
		return new(Mathf.Clamp(torque.X, -maxTorque.X, maxTorque.X),
			Mathf.Clamp(torque.Y, -maxTorque.Y, maxTorque.Y),
			Mathf.Clamp(torque.Z, -maxTorque.Z, maxTorque.Z));
	}

	[ScriptMethod]
	public void SetQuaternion(Quaternion quaternion)
	{
		_targetQuaternion = quaternion.Normalized();
		_robloxControllerEnabled = true;
	}
}
