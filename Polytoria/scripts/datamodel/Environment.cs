// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Scripting;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Polytoria.Datamodel;

[Static("Environment")]
public sealed partial class Environment : Instance
{
	private const int MaxOverlaps = 2048;
	private readonly Dictionary<string, PTSignal<Instance>> _robloxTagAddedSignals = new(StringComparer.Ordinal);
	private readonly Dictionary<string, PTSignal<Instance>> _robloxTagRemovedSignals = new(StringComparer.Ordinal);
	private readonly Dictionary<string, HashSet<Instance>> _robloxTaggedInstances = new(StringComparer.Ordinal);
	private readonly Dictionary<Instance, (Action<string> Added, Action<string> Removed)> _robloxTagObservers = [];
	private bool _robloxCollectionWatching;
	private int _robloxSignalBehavior;

	[Editable, SyncVar(ServerOnly = true)]
	public int RobloxSignalBehaviorValue
	{
		get => _robloxSignalBehavior;
		set
		{
			if (value is < 0 or > 3 || value == _robloxSignalBehavior) return;
			_robloxSignalBehavior = value;
			OnPropertyChanged();
		}
	}

	[ScriptLegacyProperty("SignalBehavior")]
	public Compatibility.Roblox.RobloxEnumItem RobloxSignalBehavior =>
		Compatibility.Roblox.RobloxEnumLibrary.TryResolveValue("SignalBehavior", _robloxSignalBehavior, out var item)
			? item! : throw new InvalidOperationException("SignalBehavior enum is unavailable.");

	[ScriptLegacyProperty("DistributedGameTime")]
	public double RobloxDistributedGameTime => (double)Root.UpTime;

	[ScriptLegacyMethod("GetTagged")]
	public Instance[] RobloxGetTagged(string tag)
	{
		EnsureRobloxCollectionWatch();
		return _robloxTaggedInstances.TryGetValue(tag, out HashSet<Instance>? instances) ? [.. instances] : [];
	}

	[ScriptLegacyMethod("GetTags")]
	public string[] RobloxGetTags(Instance instance) => [.. instance.Tags];

	[ScriptLegacyMethod("GetAllTags")]
	public string[] RobloxGetAllTags()
	{
		EnsureRobloxCollectionWatch();
		return [.. _robloxTaggedInstances.Keys];
	}

	[ScriptLegacyMethod("HasTag")]
	public bool RobloxCollectionHasTag(Instance instance, string tag) => instance.HasTag(tag);

	[ScriptLegacyMethod("AddTag")]
	public void RobloxCollectionAddTag(Instance instance, string tag) => instance.AddTag(tag);

	[ScriptLegacyMethod("RemoveTag")]
	public void RobloxCollectionRemoveTag(Instance instance, string tag) => instance.RemoveTag(tag);

	[ScriptLegacyMethod("GetInstanceAddedSignal")]
	public PTSignal<Instance> RobloxGetInstanceAddedSignal(string tag)
	{
		EnsureRobloxCollectionWatch();
		if (!_robloxTagAddedSignals.TryGetValue(tag, out PTSignal<Instance>? signal))
			_robloxTagAddedSignals[tag] = signal = new();
		return signal;
	}

	[ScriptLegacyMethod("GetInstanceRemovedSignal")]
	public PTSignal<Instance> RobloxGetInstanceRemovedSignal(string tag)
	{
		EnsureRobloxCollectionWatch();
		if (!_robloxTagRemovedSignals.TryGetValue(tag, out PTSignal<Instance>? signal))
			_robloxTagRemovedSignals[tag] = signal = new();
		return signal;
	}

	private void EnsureRobloxCollectionWatch()
	{
		if (_robloxCollectionWatching) return;
		_robloxCollectionWatching = true;
		Root.DescendantAdded.Connect(OnRobloxDescendantAdded);
		Root.DescendantRemoving.Connect(OnRobloxDescendantRemoving);
		foreach (Instance instance in Root.GetDescendants()) ObserveRobloxTags(instance);
	}

	private void OnRobloxDescendantAdded(Instance instance) => ObserveRobloxTags(instance, notify: true);
	private void OnRobloxDescendantRemoving(Instance instance)
	{
		if (!_robloxTagObservers.ContainsKey(instance)) return;
		var tags = instance.Tags.Distinct(StringComparer.Ordinal).ToArray();
		UnobserveRobloxTags(instance);
		foreach (string tag in tags)
			if (_robloxTagRemovedSignals.TryGetValue(tag, out PTSignal<Instance>? signal)) signal.Invoke(instance);
	}

	private void ObserveRobloxTags(Instance instance, bool notify = false)
	{
		if (_robloxTagObservers.ContainsKey(instance)) return;
		Action<string> added = tag =>
		{
			if (!_robloxTaggedInstances.TryGetValue(tag, out HashSet<Instance>? tagged))
				_robloxTaggedInstances[tag] = tagged = [];
			tagged.Add(instance);
			if (_robloxTagAddedSignals.TryGetValue(tag, out PTSignal<Instance>? signal)) signal.Invoke(instance);
		};
		Action<string> removed = tag =>
		{
			if (_robloxTaggedInstances.TryGetValue(tag, out HashSet<Instance>? tagged))
			{
				tagged.Remove(instance);
				if (tagged.Count == 0) _robloxTaggedInstances.Remove(tag);
			}
			if (_robloxTagRemovedSignals.TryGetValue(tag, out PTSignal<Instance>? signal)) signal.Invoke(instance);
		};
		instance.TagAdded.Connect(added); instance.TagRemoved.Connect(removed);
		_robloxTagObservers[instance] = (added, removed);
		string[] existingTags = [.. instance.Tags];
		foreach (string tag in existingTags)
		{
			if (!_robloxTaggedInstances.TryGetValue(tag, out HashSet<Instance>? tagged))
				_robloxTaggedInstances[tag] = tagged = [];
			tagged.Add(instance);
		}
		if (!notify) return;
		foreach (string tag in existingTags)
			if (_robloxTaggedInstances.TryGetValue(tag, out var tagged) && tagged.Contains(instance)
				&& _robloxTagAddedSignals.TryGetValue(tag, out var signal))
				signal.Invoke(instance);
	}

	private void UnobserveRobloxTags(Instance instance)
	{
		if (!_robloxTagObservers.Remove(instance, out var observer)) return;
		instance.TagAdded.Disconnect(observer.Added); instance.TagRemoved.Disconnect(observer.Removed);
		foreach (string tag in instance.Tags)
		{
			if (!_robloxTaggedInstances.TryGetValue(tag, out HashSet<Instance>? tagged)) continue;
			tagged.Remove(instance);
			if (tagged.Count == 0) _robloxTaggedInstances.Remove(tag);
		}
	}

	// Array of spawnpioints
	public List<Entity> SpawnPoints = [];

	private Vector3 _gravity = new(0, -85, 0);
	private Camera? _currentCamera;
	private Camera3D? _cameraOverride;
	private bool _navBaking = false;
	private readonly List<Node3D> _navTemps = [];

	internal Camera3D? CurrentGDCamera;

	[SaveInclude, ScriptProperty]
	public Camera? CurrentCamera
	{
		get
		{
			if (_currentCamera != null && _currentCamera.IsDeleted)
			{
				_currentCamera = null;
			}
			return _currentCamera;
		}
		set
		{
			_currentCamera = value;
			EnforceCamera();
		}
	}

	internal Camera3D? CameraOverride
	{
		get => _cameraOverride;
		set
		{
			_cameraOverride = value;
			EnforceCamera();
		}
	}

	public int PartCount = 0;

	private float _partDestroyHeight;
	private bool _autoGenerateNavMesh;
	private Lighting.SkyboxEnum _skybox = Lighting.SkyboxEnum.Day1;
	private bool _fogEnabled = false;
	private Color _fogColor = new(1, 1, 1);
	private float _fogStartDistance = 0;
	private float _fogEndDistance = 250;

	private NavigationRegion3D _navRegion = null!;
	private NavigationMesh _navMesh = null!;

	private bool _robloxPhysicsUnits;
	[Editable, ScriptProperty]
	public bool RobloxPhysicsUnits
	{
		get => _robloxPhysicsUnits;
		set { if (_robloxPhysicsUnits == value) return; _robloxPhysicsUnits = value; Gravity = _gravity; OnPropertyChanged(); }
	}

	[ScriptLegacyProperty("Gravity")]
	public float RobloxGravity
	{
		get => Gravity.Length();
		set
		{
			if (!float.IsFinite(value) || value < 0) throw new ArgumentOutOfRangeException(nameof(value), "Gravity must be finite and non-negative");
			Gravity = new Vector3(0, -value, 0);
		}
	}

	[Editable, ScriptProperty]
	public Vector3 Gravity
	{
		get => _gravity;
		set
		{
			_gravity = value;

			Rid space = Root.World3D.Space;
			if (_gravity == Vector3.Zero)
			{
				PhysicsServer3D.AreaSetParam(space, PhysicsServer3D.AreaParameter.Gravity, 0);
			}
			else
			{
				float strength = _gravity.Length();
				// Native rigid bodies multiply world gravity by two. Imported Roblox
				// worlds use source units, matching NPC gravity and BodyForce F/m.
				PhysicsServer3D.AreaSetParam(space, PhysicsServer3D.AreaParameter.Gravity, strength / (_robloxPhysicsUnits ? 2f : 5f));
				PhysicsServer3D.AreaSetParam(space, PhysicsServer3D.AreaParameter.GravityVector, _gravity / strength);
			}

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(-2000f)]
	public float PartDestroyHeight
	{
		get => _partDestroyHeight;
		set
		{
			_partDestroyHeight = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool AutoGenerateNavMesh
	{
		get => _autoGenerateNavMesh;
		set
		{
			_autoGenerateNavMesh = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Attributes.Obsolete("Replaced with Lighting.Skybox")]
	public Lighting.SkyboxEnum Skybox
	{
		get => _skybox;
		set
		{
			_skybox = value;
			Lighting.Skybox = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Attributes.Obsolete("Replaced with Lighting.FogEnabled")]
	public bool FogEnabled
	{
		get => _fogEnabled;
		set
		{
			_fogEnabled = value;
			Lighting.FogEnabled = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Attributes.Obsolete("Replaced with Lighting.FogColor")]
	public Color FogColor
	{
		get => _fogColor;
		set
		{
			_fogColor = value;
			Lighting.FogColor = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Attributes.Obsolete("Replaced with Lighting.FogStartDistance")]
	public float FogStartDistance
	{
		get => _fogStartDistance;
		set
		{
			_fogStartDistance = value;
			Lighting.FogStartDistance = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Attributes.Obsolete("Replaced with Lighting.FogEndDistance")]
	public float FogEndDistance
	{
		get => _fogEndDistance;
		set
		{
			_fogEndDistance = value;
			Lighting.FogEndDistance = value;
			OnPropertyChanged();
		}
	}

	private Lighting Lighting
	{
		get
		{
			Lighting lighting = Root.Lighting;

			if (lighting == null)
			{
				lighting = Globals.LoadInstance<Lighting>(Root);
				lighting.Parent = Root;
			}

			return lighting;
		}
	}

	internal void EnforceCamera()
	{
		if (CameraOverride != null)
		{
			CameraOverride.MakeCurrent();
			CurrentGDCamera = CameraOverride;
		}
		else
		{
			CurrentCamera?.Camera3D?.MakeCurrent();
			CurrentGDCamera = CurrentCamera?.Camera3D;
		}
	}

	public override void Init()
	{
		_navRegion = new();
		GDNode.AddChild(_navRegion, false, Node.InternalMode.Front);
		_navRegion.BakeFinished += OnNavMeshBaked;
		if (Root.IsLoaded)
		{
			OnReady();
		}
		else
		{
			Root.Loaded.Once(OnReady);
		}
		base.Init();
	}

	public override void PreDelete()
	{
		if (_robloxCollectionWatching)
		{
			Root.DescendantAdded.Disconnect(OnRobloxDescendantAdded);
			Root.DescendantRemoving.Disconnect(OnRobloxDescendantRemoving);
			foreach (Instance instance in _robloxTagObservers.Keys.ToArray()) UnobserveRobloxTags(instance);
			_robloxCollectionWatching = false;
		}
		if(GodotObject.IsInstanceValid(_navRegion))_navRegion.BakeFinished -= OnNavMeshBaked;
		SpawnPoints.Clear();
		_navTemps.Clear();
		base.PreDelete();
	}

	private void OnReady()
	{
		if (AutoGenerateNavMesh)
		{
			RebuildNavMesh();
		}
	}

	private void OnNavMeshBaked()
	{
		foreach (var item in _navTemps)
		{
			item.QueueFree();
		}

		_navTemps.Clear();
		_navBaking = false;
	}


	public void RegisterSpawnPoint(Entity spawnpoint)
	{
		if (spawnpoint.IsDeleted || !spawnpoint.IsSpawn || !spawnpoint.IsDescendantOf(this) || SpawnPoints.Contains(spawnpoint)) return;
		SpawnPoints.Add(spawnpoint);
	}

	public void UnregisterSpawnPoint(Entity spawnpoint)
	{
		while (SpawnPoints.Remove(spawnpoint)) { }
	}

	[ScriptMethod]
	public RayResult? Raycast(Vector3 origin, Vector3 direction, float maxDistance = 10000f, Instance[]? ignoreList = null, uint passthroughMask = 0)
	{
		if (!IsValidRayQuery(origin, direction, maxDistance)) return null;
		direction = direction.Normalized();
		PhysicsDirectSpaceState3D spaceState = Root.World3D.DirectSpaceState;
		Godot.Collections.Array<Rid> ignoreRids = ignoreList != null ? PhysicalsToArray(ignoreList) : new();
		using var ignoreOwner=(Godot.Collections.Array)ignoreRids;

		using PhysicsRayQueryParameters3D query = new()
		{
			From = origin,
			To = origin + direction * maxDistance,
			CollideWithAreas = true,
			CollideWithBodies = true,
		};

		while (true)
		{
			query.Exclude = ignoreRids;
			using Godot.Collections.Dictionary result = spaceState.IntersectRay(query);

			if (result.Count == 0) break;

			Rid colliderRid = (Rid)result["rid"];
			ignoreRids.Add(colliderRid);

			Node collider = (Node)(GodotObject)result["collider"];
			Instance? instance = ColliderToInstance(collider);
			if (instance is Physical p)
			{
				if ((p.RayPassthrough & passthroughMask) != 0) continue;
			}

			Vector3 hitPos = (Vector3)result["position"];
			Vector3 normal = (Vector3)result["normal"];
			return new()
			{
				Origin = origin,
				Direction = direction,
				Position = hitPos,
				Normal = normal,
				Distance = (origin - hitPos).Length(),
				Instance = instance,
			};
		}

		return null;
	}

	[ScriptMethod]
	public RayResult[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance = 1000, Instance[]? ignoreList = null)
	{
		if (!IsValidRayQuery(origin, direction, maxDistance)) return [];
		direction = direction.Normalized();
		PhysicsDirectSpaceState3D spaceState = Root.World3D.DirectSpaceState;
		Godot.Collections.Array<Rid> ignoreRids = ignoreList != null ? PhysicalsToArray(ignoreList) : new();
        using var ignoreOwner=(Godot.Collections.Array)ignoreRids;
		List<RayResult> rayResults = [];
		HashSet<Instance> hitInstances = [];

		using PhysicsRayQueryParameters3D query = new()
		{
			From = origin,
			To = origin + direction * maxDistance,
			CollideWithAreas = true,
			CollideWithBodies = true,
		};
		while (true)
		{
			query.Exclude = ignoreRids;
			using Godot.Collections.Dictionary result = spaceState.IntersectRay(query);

			if (result.Count == 0)
				break;

			Vector3 hitPos = (Vector3)result["position"];
			Vector3 normal = (Vector3)result["normal"];
			Rid colliderRid = (Rid)result["rid"];
			ignoreRids.Add(colliderRid);
			Node collider = (Node)(GodotObject)result["collider"];
			Instance? instance = ColliderToInstance(collider);
			if (instance != null && !hitInstances.Add(instance))
				continue;

			rayResults.Add(new()
			{
				Origin = origin,
				Direction = direction,
				Position = hitPos,
				Normal = normal,
				Distance = (origin - hitPos).Length(),
				Instance = instance
			});
		}

		return [.. rayResults];
	}

	[ScriptMethod]
	public RayResult[] RaycastGather(Vector3 origin, Vector3 direction, float maxDistance = 10000f, Instance[]? ignoreList = null, uint passthroughMask = 0)
	{
		if (!IsValidRayQuery(origin, direction, maxDistance)) return [];
		direction = direction.Normalized();
		PhysicsDirectSpaceState3D spaceState = Root.World3D.DirectSpaceState;
		Godot.Collections.Array<Rid> ignoreRids = ignoreList != null ? PhysicalsToArray(ignoreList) : new();
		using var ignoreOwner = (Godot.Collections.Array)ignoreRids;
		List<RayResult> rayResults = [];
		Instance? prevInstance = null;

		using PhysicsRayQueryParameters3D query = new()
		{
			From = origin,
			To = origin + direction * maxDistance,
			CollideWithAreas = true,
			CollideWithBodies = true,
		};

		while (true)
		{
			query.Exclude = ignoreRids;
			using Godot.Collections.Dictionary result = spaceState.IntersectRay(query);

			if (result.Count == 0) break;

			Node collider = (Node)(GodotObject)result["collider"];
			Instance? instance = ColliderToInstance(collider);
			Rid colliderRid = (Rid)result["rid"];
			ignoreRids.Add(colliderRid);

			// possibly janky workaround for CanCollide=true parts being hit twice
			if (instance != null && instance == prevInstance) continue;
			prevInstance = instance;

			Vector3 hitPos = (Vector3)result["position"];
			Vector3 normal = (Vector3)result["normal"];
			rayResults.Add(new()
			{
				Origin = origin,
				Direction = direction,
				Position = hitPos,
				Normal = normal,
				Distance = (origin - hitPos).Length(),
				Instance = instance,
			});

			if (instance is Physical p)
			{
				if ((p.RayPassthrough & passthroughMask) != 0) continue;
			}
			break;
		}

		return [.. rayResults];
	}

	internal static bool IsValidRayQuery(Vector3 origin, Vector3 direction, float maxDistance) =>
		origin.IsFinite() && direction.IsFinite() && !direction.IsZeroApprox()
		&& float.IsFinite(maxDistance) && maxDistance > 0;

	internal static bool HasPositiveDimensions(Vector3 size) =>
		size.IsFinite() && size.X > 0f && size.Y > 0f && size.Z > 0f;

	private static Instance? ColliderToInstance(Node collider)
	{
		Instance? instance = null;

		if (collider is Area3D a3d)
		{
			instance = Physical.GetPhysicalFromCollider(a3d);
		}

		if (collider is PhysicsBody3D r)
		{
			instance = (Instance?)GetNetObjFromProxy(r);
		}
        if(instance==null)
            for(Node? parent=collider.GetParent();parent!=null;parent=parent.GetParent())
                if(parent is HannabonTerrainNode&&GetNetObjFromProxy(parent) is RobloxTerrain terrain)return terrain;
		return instance;
	}

	[ScriptMethod]
	public Instance[] OverlapSphere(Vector3 origin, float radius, Instance[]? ignoreList = null)
	{
		if (!origin.IsFinite() || !float.IsFinite(radius)) return [];
		radius = Mathf.Abs(radius);
		if (radius <= 0) return [];
		Transform3D t = new(Basis.Identity, origin);

		using var shape = new SphereShape3D { Radius = radius };
		using PhysicsShapeQueryParameters3D query = new()
		{
			Shape = shape,
			Transform = t,
			CollideWithAreas = true,
			CollideWithBodies = true
		};

		return PerformOverlap(ignoreList, query);
	}

	[ScriptMethod]
	public Instance[] OverlapBox(Vector3 pos, Vector3 size, Vector3 rot, Instance[]? ignoreList = null)
	{
		if (!pos.IsFinite() || !size.IsFinite() || !rot.IsFinite()) return [];
		size = size.Abs();
		if (!HasPositiveDimensions(size)) return [];
		Transform3D t = new()
		{
			Origin = pos
		};
		// Match Dynamic.Rotation: world-space Euler angles in degrees.
		Quaternion q = Quaternion.FromEuler(rot.DegToRad());
		Basis basis = new(q);
		t.Basis = basis;

		using var shape = new BoxShape3D { Size = size };
		using PhysicsShapeQueryParameters3D query = new()
		{
			Shape = shape,
			Transform = t,
			CollideWithAreas = true,
			CollideWithBodies = true
		};

		return PerformOverlap(ignoreList, query);
	}

	private Instance[] PerformOverlap(Instance[]? ignoreList, PhysicsShapeQueryParameters3D query)
	{
		if (Root?.World3D?.DirectSpaceState is not { } spaceState) return [];
		Godot.Collections.Array<Rid> ignoreRids = ignoreList != null ? PhysicalsToArray(ignoreList) : new();
		using var ignoreOwner = (Godot.Collections.Array)ignoreRids;
		query.Exclude = ignoreRids;

		Godot.Collections.Array<Godot.Collections.Dictionary> results = spaceState.IntersectShape(query, MaxOverlaps);
		using var resultsOwner = (Godot.Collections.Array)results;
		HashSet<Instance> intersects = [];

		foreach (Godot.Collections.Dictionary result in results)
		{
			using var resultOwner = result;
			if (result["collider"].AsGodotObject() is not Node collider) continue;
			Instance? i = ColliderToInstance(collider);

			if (i != null)
			{
				intersects.Add(i);
			}
		}

		return [.. intersects];
	}

	[ScriptMethod]
	public RayResult[] Spherecast(Vector3 origin, float radius, Vector3 direction, float maxDistance = 1000f, Instance[]? ignoreList = null, int maxResults = 1)
	{
		if (!float.IsFinite(radius) || !IsValidRayQuery(origin, direction, maxDistance) || maxResults <= 0) return [];
		radius = Mathf.Abs(radius);
		if (radius <= 0) return [];
		return PerformShapecast(new SphereShape3D() { Radius = radius }, new(Basis.Identity, origin), direction, maxDistance, ignoreList, maxResults);
	}

	private RayResult[] PerformBoxcast(Vector3 size, Transform3D transform, Vector3 direction, float maxDistance, Instance[]? ignoreList, int maxResults)
	{
		return PerformShapecast(new BoxShape3D() { Size = size }, transform, direction, maxDistance, ignoreList, maxResults);
	}

	[ScriptMethod]
	public RayResult[] Boxcast(Vector3 origin, Vector3 size, Vector3 rot, Vector3 direction, float maxDistance = 1000f, Instance[]? ignoreList = null, int maxResults = 1)
	{
		if (!origin.IsFinite() || !size.IsFinite() || !rot.IsFinite() || !IsValidRayQuery(origin, direction, maxDistance) || maxResults <= 0) return [];
		size = size.Abs();
		if (!HasPositiveDimensions(size)) return [];
		return PerformBoxcast(size, new(Basis.FromEuler(rot.DegToRad()), origin), direction, maxDistance, ignoreList, maxResults);
	}

	[ScriptMethod]
	public RayResult[] Boxcast(Vector3 origin, Vector3 size, Quaternion q, Vector3 direction, float maxDistance = 1000f, Instance[]? ignoreList = null, int maxResults = 1)
	{
		if (!origin.IsFinite() || !size.IsFinite() || !q.IsFinite() || q.LengthSquared() < 0.000001f
			|| !IsValidRayQuery(origin, direction, maxDistance) || maxResults <= 0) return [];
		size = size.Abs();
		if (!HasPositiveDimensions(size)) return [];
		return PerformBoxcast(size, new(new(q.Normalized()), origin), direction, maxDistance, ignoreList, maxResults);
	}

	private RayResult[] PerformShapecast(Resource shape, Transform3D transform, Vector3 direction, float maxDistance, Instance[]? ignoreList, int maxResults)
	{
		// Each caller creates this shape exclusively for this synchronous query.
		using var shapeOwner = shape;
		if (maxResults <= 0 || !transform.Origin.IsFinite() || !transform.Basis.IsFinite()
			|| !IsValidRayQuery(transform.Origin, direction, maxDistance)) return [];
		maxResults = Math.Min(maxResults, MaxOverlaps);
		direction = direction.Normalized();
		if (Root?.World3D?.DirectSpaceState is not { } spaceState) return [];
		Godot.Collections.Array<Rid> ignoreRids = ignoreList != null ? PhysicalsToArray(ignoreList) : new();
		using var ignoreOwner = (Godot.Collections.Array)ignoreRids;

		Vector3 motion = direction * maxDistance;

		using PhysicsShapeQueryParameters3D query = new()
		{
			Shape = shape,
			Motion = motion,
			CollideWithAreas = true,
			CollideWithBodies = true,
		};

		List<RayResult> results = new(maxResults);

		while (results.Count < maxResults)
		{
			query.Transform = transform;
			query.Exclude = ignoreRids;

			// where do we hit?
			float[] fractions = spaceState.CastMotion(query);
			if (fractions.Length < 2) break;
			float collisionFraction = fractions[1];
			if (collisionFraction == 1f) break; // moved all of the way, no collision

			// what do we hit?
			query.Transform = transform.Translated(motion * (collisionFraction + 1e-5f));
			using Godot.Collections.Dictionary result = spaceState.GetRestInfo(query);
			if (result.Count == 0) break;

			Rid colliderRid = (Rid)result["rid"];
			ignoreRids.Add(colliderRid);

			// GetRestInfo doesn't provide the collider, grab it manually
			Node collider = (Node)GodotObject.InstanceFromId((ulong)result["collider_id"])!;
			Instance? instance = ColliderToInstance(collider);

			Vector3 hitPos = (Vector3)result["point"];
			Vector3 normal = (Vector3)result["normal"];
			results.Add(new()
			{
				Origin = transform.Origin,
				Direction = direction,
				Position = hitPos,
				Normal = normal,
				Distance = maxDistance * collisionFraction,
				Instance = instance,
			});
		}

		return [.. results];
	}

	[ScriptMethod, Attributes.Obsolete("Explosion can be created using Instance.New('Explosion')")]
	public void CreateExplosion(Vector3 position, float radius = 10f, float force = 5000f, bool affectAnchored = true, PTCallback? callback = null, float damage = 10000f)
	{
		Explosion explod = New<Explosion>();
		explod.Position = position;
		explod.Radius = radius;
		explod.Force = force;
		explod.AffectAnchored = affectAnchored;
		explod.Damage = damage;
		if (callback != null)
		{
			explod.Touched.Connect((Instance hitted) =>
			{
				callback.Invoke(hitted);
			});
		}
		explod.Parent = Root.Environment;
	}

	[ScriptMethod]
	public void RebuildNavMesh(Instance? root = null)
	{
		if (_navBaking) return;
		_navBaking = true;
		_navMesh = new()
		{
			AgentRadius = 2.25f,
			AgentHeight = 6,
			AgentMaxSlope = 70,
			CellSize = 0.75f,
			CellHeight = 1,
			AgentMaxClimb = 1.5f
		};

		_navTemps.Clear();

		// Build navigation mesh
		IEnumerable<Instance> sources = root == null || root == this
			? GetDescendants()
			: new[] { root! }.Concat(root.GetDescendants());
		StaticBody3D? collisionSource = null;
		foreach (Instance i in sources)
		{
			if (i is Part part && part.CanCollide is true)
			{
				// One static body can own all of the temporary collision shapes used
				// by the bake. Creating one body node per part bloats the scene tree
				// and navigation bake setup on large places.
				if (collisionSource == null)
				{
					collisionSource = new StaticBody3D();
					_navRegion.AddChild(collisionSource);
					_navTemps.Add(collisionSource);
				}

				CollisionShape3D collisionShape = new()
				{
					Shape = part.ColliderShape
				};
				collisionSource.AddChild(collisionShape);
				collisionShape.GlobalTransform = part.GetGlobalTransform();

			}
			else if (i is Mesh m && m.CanCollide is true)
			{
				Node3D md = (Node3D)m.GDNode.Duplicate();
				_navRegion.AddChild(md);
				_navTemps.Add(md);
			}
		}
		_navRegion.NavigationMesh = _navMesh;
		_navRegion.BakeNavigationMesh();
	}

	[ScriptMethod]
	public Vector3 GetPointOnNavMesh(Vector3 toPoint, float maxDistance = float.PositiveInfinity)
	{
		if (!toPoint.IsFinite() || maxDistance < 0 || float.IsNaN(maxDistance))
			return Vector3.Zero;
		Vector3 closestPoint = NavigationServer3D.MapGetClosestPoint(Root.World3D.NavigationMap, toPoint);
		return toPoint.DistanceSquaredTo(closestPoint) <= maxDistance * maxDistance
			? closestPoint
			: Vector3.Zero;
	}

	private static Godot.Collections.Array<Rid> PhysicalsToArray(Instance[] instance)
	{
		Godot.Collections.Array<Rid> rids = [];
		HashSet<Rid> seenRids = [];
		HashSet<Instance> seenInstances = [];
		Stack<Instance> pending = new();
		foreach (Instance inst in instance)
		{
			if (inst != null && !inst.IsDeleted && seenInstances.Add(inst)) pending.Push(inst);
		}

		while (pending.Count > 0)
		{
			Instance inst = pending.Pop();
			if (inst is Physical p)
				foreach (Rid rid in p.GetRids())
					if (seenRids.Add(rid)) rids.Add(rid);
            if(inst is RobloxTerrain terrain&&GodotObject.IsInstanceValid(terrain.GDNode))
            {
                using var colliders=(Godot.Collections.Array)terrain.GDNode.FindChildren("*","CollisionObject3D",true,false);
                foreach(var item in colliders)
                    if(item.AsGodotObject() is CollisionObject3D body&&seenRids.Add(body.GetRid()))rids.Add(body.GetRid());
            }

#if CREATOR
			if (inst is Dynamic dyn && dyn.HasBound)
			{
				Rid rid = dyn.GetBoundRid();
				if (seenRids.Add(rid)) rids.Add(rid);
			}
#endif

			foreach (Instance child in inst.Children)
				if (!child.IsDeleted && seenInstances.Add(child)) pending.Push(child);
		}
		return rids;
	}

	public struct RayResult : IScriptObject
	{
		[ScriptProperty] public Vector3 Origin { get; set; }
		[ScriptProperty] public Vector3 Direction { get; set; }
		[ScriptProperty] public Vector3 Position { get; set; }
		[ScriptProperty] public Vector3 Normal { get; set; }
		[ScriptProperty] public float Distance { get; set; }
		[ScriptProperty] public Instance? Instance { get; set; }

		public override readonly int GetHashCode()
		{
			return HashCode.Combine(Origin, Direction, Position, Normal);
		}
	}
}
