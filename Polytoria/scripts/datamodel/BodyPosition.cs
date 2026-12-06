// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Scripting.Datatypes;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class BodyPosition : Instance
{
	private Vector3 _targetPosition = new(0, 0, 0);
	private float _force = 0;
	private float _acceptanceDistance = 2;
	private float _robloxP = 10000;
	private float _robloxD = 1250;
	private Vector3 _robloxMaxForce = Vector3.One * 400000;
	private bool _robloxControllerEnabled;

	[Editable]
	public Vector3 RobloxPositionNative
	{
		get => _targetPosition;
		set { if (!value.IsFinite()) return; _targetPosition = value; _robloxControllerEnabled = true; OnPropertyChanged(); }
	}
	[ScriptLegacyProperty("Position")]
	public PTVector3 RobloxPosition
	{
		get => PTVector3.FromGDClass(RobloxCFrame.ToRoblox(_targetPosition));
		set => RobloxPositionNative = RobloxCFrame.ToGodot(value.vector);
	}
	[Editable, ScriptLegacyProperty("P")]
	public float RobloxP { get => _robloxP; set { if (!float.IsFinite(value)) return; _robloxP = Mathf.Max(0, value); _robloxControllerEnabled = true; OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("D")]
	public float RobloxD { get => _robloxD; set { if (!float.IsFinite(value)) return; _robloxD = Mathf.Max(0, value); _robloxControllerEnabled = true; OnPropertyChanged(); } }
	[Editable]
	public Vector3 RobloxMaxForceNative { get => _robloxMaxForce; set { _robloxMaxForce = RobloxBodyMoverTarget.Limits(value, _robloxMaxForce); _robloxControllerEnabled = true; OnPropertyChanged(); } }
	[ScriptLegacyProperty("MaxForce")]
	public PTVector3 RobloxMaxForce { get => PTVector3.FromGDClass(_robloxMaxForce); set => RobloxMaxForceNative = value.vector.Abs(); }

	[Editable, ScriptProperty]
	public Vector3 TargetPosition
	{
		get => _targetPosition;
		set
		{
			if (!value.IsFinite()) return;
			_targetPosition = value;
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

	[Editable, ScriptProperty, DefaultValue(2)]
	public float AcceptanceDistance
	{
		get => _acceptanceDistance;
		set
		{
			_acceptanceDistance = float.IsFinite(value) ? Mathf.Max(0, value) : 0;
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
		Vector3 gdPos = _targetPosition;
		if (Parent != null)
		{
			if (RobloxBodyMoverTarget.Resolve(Parent) is NPC npc)
			{
				if (_robloxControllerEnabled)
				{
					if (!npc.Anchored && double.IsFinite(delta) && delta > 0)
					{
						float mass = Mathf.Max(Physical.MinMass, npc.RobloxGetMass());
						Vector3 force = RobloxBodyMoverTarget.PositionForce(gdPos - npc.GetGlobalPosition(),
							npc.CharacterVelocity, _robloxP, _robloxD, _robloxMaxForce, mass, (float)delta);
						npc.CharacterVelocity += force / mass * (float)delta;
					}
				}
				else if (npc.GetGlobalPosition().DistanceTo(gdPos) > AcceptanceDistance)
				{
					// Roblox Position is world space; using the NPC's local Position
					// here made a parented NPC accelerate toward the wrong point.
					Vector3 currentPos = npc.GetGlobalPosition();
					Vector3 direction = (TargetPosition - currentPos).Normalized();
					float distance = currentPos.DistanceTo(TargetPosition);

					float forceMagnitude = Mathf.Min(Force * distance, Force);
					Vector3 forceVector = direction * forceMagnitude * (float)delta;

					npc.CharacterVelocity += forceVector;
				}
			}
			else if ((Parent is Physical part ? VehicleWeldAssembly.ResolveBody(part) : Parent.GDNode) is RigidBody3D rigid3D)
			{
				Vector3 currentPos = ((Node3D)Parent.GDNode).GlobalPosition;
				Vector3 lever = currentPos - rigid3D.GlobalPosition;
				Vector3 pointVelocity = rigid3D.LinearVelocity + rigid3D.AngularVelocity.Cross(lever);

				if (_robloxControllerEnabled)
				{
					Vector3 force = RobloxBodyMoverTarget.PositionForce(gdPos - currentPos, pointVelocity,
						_robloxP, _robloxD, _robloxMaxForce, Mathf.Max(rigid3D.Mass, Physical.MinMass), (float)delta);
					rigid3D.ApplyForce(force, lever);
				}
				else if (currentPos.DistanceSquaredTo(gdPos) > AcceptanceDistance * AcceptanceDistance)
				{
					Vector3 dir = gdPos - currentPos;
					Vector3 targetVelocity = dir * Force;
					if (!rigid3D.LinearVelocity.IsEqualApprox(targetVelocity)) rigid3D.LinearVelocity = targetVelocity;
				}
				else if (!rigid3D.LinearVelocity.IsZeroApprox())
				{
					rigid3D.LinearVelocity = Vector3.Zero;
				}
			}
		}
		base.PhysicsProcess(delta);
	}
}
