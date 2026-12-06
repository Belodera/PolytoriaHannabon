// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Resources;
using Polytoria.Scripting;
using Polytoria.Shared;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Explosion : Dynamic
{
	private const float ExplosionParticleTimeSec = 10f;

	private GpuParticles3D _particle = null!;
	private float _radius = 10;
	private float _force = 5000;
	private bool _affectAnchored = false;
	private float _damage = 100000;
	private bool _affectWelds;
	private bool _useEffects = true;
	private bool _hasIgnited;

	[Editable, ScriptProperty]
	public float Radius
	{
		get => _radius;
		set
		{
			_radius = float.IsFinite(value) ? Mathf.Max(0, value) : 0;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float Force
	{
		get => _force;
		set
		{
			_force = float.IsFinite(value) ? Mathf.Max(0, value) : 0;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool AffectAnchored
	{
		get => _affectAnchored;
		set
		{
			_affectAnchored = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float Damage
	{
		get => _damage;
		set
		{
			_damage = float.IsFinite(value) ? Mathf.Max(0, value) : 0;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool AffectWelds
	{
		get => _affectWelds;
		set
		{
			_affectWelds = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool UseEffects
	{
		get => _useEffects;
		set
		{
			_useEffects = value;
			OnPropertyChanged();
		}
	}

	[ScriptProperty] public PTFunction? AffectPredicate { get; set; }

	[ScriptProperty] public PTSignal<Instance> Touched { get; private set; } = new();

	public override Node CreateGDNode()
	{
		return Globals.LoadNetworkedObjectScene(ClassName)!;
	}

	public override void Init()
	{
		base.Init();
		_particle = GDNode.GetNode<GpuParticles3D>("Particles");
		_particle.Visible = false;
	}

	public override void Ready()
	{
		TryIgnite();
		base.Ready();
	}

	public override void EnterTree()
	{
		TryIgnite();
		base.EnterTree();
	}

	private async void TryIgnite()
	{
		if (_hasIgnited || !IsNetworkReady || IsHidden || IsDeleted) return;
		_hasIgnited = true;
		World world = Root;

		Sound? s = null;
		if (_useEffects)
		{
			_particle.Scale = Vector3.One * _radius / 15;
			_particle.Visible = true;
			_particle.Emitting = true;

			if (!world.Network.IsServer)
			{
				BuiltInAudioAsset audio = New<BuiltInAudioAsset>();
				audio.AudioPreset = BuiltInAudioAsset.BuiltInAudioPresetEnum.Explosion;

				s = New<Sound>();
				s.Audio = audio;
				s.PlayInWorld = true;
				s.Parent = this;
				s.LocalPosition = Vector3.Zero;
			}
		}

		if (world.Network.IsServer)
		{
			Instance[] overlaps = world.Environment.OverlapSphere(Position, Radius);
			HashSet<Physical> affectedBodies = [];

			foreach (Instance item in overlaps)
			{
				if (IsDeleted || world.IsDeleted || !ReferenceEquals(Root, world)) return;
				if (item.IsDeleted || !ReferenceEquals(item.Root, world)) continue;

				Touched.Invoke(item);
				if (IsDeleted || world.IsDeleted || !ReferenceEquals(Root, world)) return;
				if (item.IsDeleted || !ReferenceEquals(item.Root, world)) continue;

				if (AffectPredicate != null)
				{
					object?[] res = await AffectPredicate.Call(item);
					if (IsDeleted || world.IsDeleted || !ReferenceEquals(Root, world)) return;
					if (item.IsDeleted || !ReferenceEquals(item.Root, world)) continue;
					if (!(res.Length == 1 && res[0] is bool b && b))
					{
						continue;
					}
				}

				if (item is Entity e && !item.IsDescendantOfClass("Accessory"))
				{
					if (e.Anchored && !AffectAnchored && AffectPredicate == null) continue;

					RigidBody rootBody = VehicleWeldAssembly.ResolveOwner(e) as RigidBody ?? e;
					RigidBody3D body = rootBody.GDRigidBody;
					Vector3 applicationPoint = e.GDRigidBody.GlobalPosition;
					Vector3 direction = applicationPoint - GetGlobalTransform().Origin;
					float distance = direction.Length();
					bool unanchor = true;

					direction = direction.Normalized();

					if ((e.Size.X > Radius * 1.3 || e.Size.Y > Radius * 1.3 || e.Size.Z > Radius * 1.3) && AffectPredicate == null)
					{
						unanchor = false;
					}

					if (unanchor)
					{
						e.Anchored = false;
					}

					float forceMagnitude = Radius > Mathf.Epsilon
						? Force * Mathf.Max(0, 1 - distance / Radius)
						: 0;
					Vector3 force = direction * forceMagnitude / 100;

					if (VehicleWeldAssembly.TryMarkImpulseTarget(affectedBodies, rootBody))
						body.ApplyImpulse(force, VehicleWeldAssembly.ApplicationOffset(applicationPoint, body.GlobalPosition));

					if (_affectWelds)
					{
						foreach (Weld w in Weld.GetWeldsFor(e))
						{
							if (w.Enabled)
								w.Break();
						}
					}
				}
				else if (item is NPC npc)
				{
					if (npc.IsDead) continue;

					npc.TakeDamage(Damage);
					AddNPCExplosionForce(npc);
				}
			}
		}

		// Play sound on next frame, needed to be loaded
		if (s != null)
		{
			Callable.From(s.Play).CallDeferred();
		}

		await Globals.Singleton.WaitAsync(ExplosionParticleTimeSec);
		if (IsDeleted || world.IsDeleted || !ReferenceEquals(Root, world)) return;

		if (world.Network.IsServer)
		{
			Delete();
		}
	}

	private void AddNPCExplosionForce(NPC npc)
	{
		float force = Force * 0.02f;
		Vector3 dir = npc.GetGlobalTransform().Origin - GetGlobalTransform().Origin;
		float wearoff = 1 - (dir.Length() / (Radius * 2f));
		wearoff = Mathf.Max(Mathf.Clamp(wearoff, 0, 1), 0.1f);
		Vector3 f = dir.Normalized() * force;
		f.X *= 1.5f;
		f.Z *= 1.5f;

		npc.CharacterVelocity += f * wearoff;
	}
}
