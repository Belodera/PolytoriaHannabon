// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Scripting;
using Polytoria.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Seat : Part
{
	private bool _canPlayerSit = true;
	private bool _canNPCSit = false;
	private bool _robloxDisabled;
	private float _robloxSteerFloat;
	private float _robloxThrottleFloat;
	private bool _sitDirectionLocked = true;
	private bool _robloxHeadsUpDisplay = true;
	private float _robloxMaxSpeed = 25;
	private int _robloxSteer;
	private int _robloxThrottle;
	private float _robloxTorque = 10;
	private float _robloxTurnSpeed = 1;
	private const ulong BrowserWheelRigCacheDurationMs = 250;
	private sealed class SharedBrowserWheelRig
	{
		public ulong ExpiresAt;
		public Part[] Wheels = [];
		public Godot.Rid[] Excluded = [];
		public bool HasWheelRig;
	}
	private static readonly ConditionalWeakTable<Model, SharedBrowserWheelRig> SharedBrowserWheelRigs = new();
	private static readonly ConditionalWeakTable<Physical, SharedBrowserWheelRig> SharedBrowserAssemblyWheelRigs = new();
	private Part[] _browserWheelParts = [];
	private Godot.Collections.Array<Godot.Rid> _browserWheelExcluded = [];
	private Godot.PhysicsRayQueryParameters3D? _browserWheelQuery;
	private bool _browserHasWheelRig;
	private ulong _browserWheelRigCacheExpiresAt;
	private ulong _nextBrowserDriveTraceAt;
	private static readonly bool TraceBrowserDrive =
		System.Environment.GetEnvironmentVariable("HANNABON_NEXUS_CAPTURE_VISUALS") == "1";

	[Editable, ScriptLegacyProperty("HeadsUpDisplay")]
	public bool RobloxHeadsUpDisplay { get => _robloxHeadsUpDisplay; set { _robloxHeadsUpDisplay = value; OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("MaxSpeed")]
	public float RobloxMaxSpeed { get => _robloxMaxSpeed; set { if (!float.IsFinite(value)) return; _robloxMaxSpeed = System.Math.Max(0, value); OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("Steer")]
	public int RobloxSteer { get => _robloxSteer; set => RobloxSteerFloat = System.Math.Clamp(value, -1, 1); }
	[Editable, ScriptLegacyProperty("Throttle")]
	public int RobloxThrottle { get => _robloxThrottle; set => RobloxThrottleFloat = System.Math.Clamp(value, -1, 1); }
	[Editable, ScriptLegacyProperty("SteerFloat")]
	public float RobloxSteerFloat
	{
		get => _robloxSteerFloat;
		set
		{
			float next = float.IsFinite(value) ? System.Math.Clamp(value, -1, 1) : 0;
			if (_robloxSteerFloat == next) return;
			_robloxSteerFloat = next;
			int legacy = (int)System.Math.Round(next);
			if (_robloxSteer != legacy) { _robloxSteer = legacy; OnPropertyChanged(nameof(RobloxSteer)); }
			OnPropertyChanged();
		}
	}
	[Editable, ScriptLegacyProperty("ThrottleFloat")]
	public float RobloxThrottleFloat
	{
		get => _robloxThrottleFloat;
		set
		{
			float next = float.IsFinite(value) ? System.Math.Clamp(value, -1, 1) : 0;
			if (_robloxThrottleFloat == next) return;
			_robloxThrottleFloat = next;
			int legacy = (int)System.Math.Round(next);
			if (_robloxThrottle != legacy) { _robloxThrottle = legacy; OnPropertyChanged(nameof(RobloxThrottle)); }
			OnPropertyChanged();
		}
	}
	[Editable, ScriptLegacyProperty("Disabled")]
	public bool RobloxDisabled
	{
		get => _robloxDisabled;
		set { if (_robloxDisabled == value) return; _robloxDisabled = value; OnPropertyChanged(); EnsureVehicleEntryPrompt(); }
	}

	[ScriptMethod("Sit", ConvertParamsToGD = false)]
	public void RobloxSit(Instance humanoid)
	{
        if (humanoid is RobloxHumanoid standalone && standalone.SeatController == null)
        { standalone.TrySitStandalone(this); return; }
		NPC? controller = humanoid is RobloxHumanoid proxy ? proxy.SeatController : humanoid as NPC;
		if (controller == null) throw new System.ArgumentException("Seat:Sit expects a Humanoid", nameof(humanoid));
		controller.Sit(this);
	}
	[Editable, ScriptLegacyProperty("Torque")]
	public float RobloxTorque { get => _robloxTorque; set { if (!float.IsFinite(value)) return; _robloxTorque = System.Math.Max(0, value); OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("TurnSpeed")]
	public float RobloxTurnSpeed { get => _robloxTurnSpeed; set { if (!float.IsFinite(value)) return; _robloxTurnSpeed = System.Math.Max(0, value); OnPropertyChanged(); } }

	private NPC? _occupant = null;
    private RobloxHumanoid? _standaloneOccupant;
    internal void SetStandaloneOccupant(RobloxHumanoid? humanoid)
    {
        _standaloneOccupant = humanoid;
        OnPropertyChanged(nameof(Occupant));
        EnsureVehicleEntryPrompt();
    }

	[SyncVar, ScriptProperty]
	public NPC? Occupant
	{
		get
		{
			if (_occupant != null && _occupant.IsDeleted)
			{
				_occupant = null;
				VehicleWeldAssembly.InvalidateSeatSelection(this);
				EnsureVehicleEntryPrompt();
			}
			return _occupant;
		}
		set
		{
			if (ReferenceEquals(_occupant, value)) return;
			_occupant = value;
			VehicleWeldAssembly.InvalidateSeatSelection(this);
			OnPropertyChanged();
			EnsureVehicleEntryPrompt();
		}
	}
	[ScriptLegacyProperty("Occupant")]
	public RobloxHumanoid? RobloxOccupant
	{
		get
		{
            if (_standaloneOccupant is { IsDeleted: false } standalone) return standalone;
			if (Occupant?.Character is not CharacterModel character) return null;
			foreach (Instance child in character.GetChildren()) if (child is RobloxHumanoid humanoid) return humanoid;
			return null;
		}
	}

	[Editable, ScriptProperty, DefaultValue(true)]
	public bool CanPlayerSit
	{
		get => _canPlayerSit;
		set
		{
			_canPlayerSit = value;
			OnPropertyChanged();
			EnsureVehicleEntryPrompt();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool CanNPCSit
	{
		get => _canNPCSit;
		set
		{
			_canNPCSit = value;
			OnPropertyChanged();
		}
	}
	[Editable, ScriptProperty, DefaultValue(true)]
	public bool SitDirectionLocked
	{
		get => _sitDirectionLocked;
		set
		{
			_sitDirectionLocked = value;
			OnPropertyChanged();
		}
	}

	[ScriptProperty] public PTSignal<NPC> Sat { get; private set; } = new();
	[ScriptProperty] public PTSignal<NPC> Vacated { get; private set; } = new();

	public override void Init()
	{
		base.Init();
		if (Root.Network.IsServer)
		{
			Touched.Connect(OnSeatTouched);
			EnsureVehicleEntryPrompt();
		}
	}

	private void EnsureVehicleEntryPrompt()
	{
		// A vehicle seat is normally claimed by physical contact. That is not
		// reachable in browser rooms when the chassis occludes the seat and the
		// browser player is server-authoritative. Use the existing Roblox prompt
		// path as the intentional, range-checked entry affordance.
		if (Root?.Network?.IsServer != true) return;
		InteractionPrompt? existing = null;
		foreach (Instance child in Children)
			if (child is InteractionPrompt prompt && prompt.Name == "VehicleEntryPrompt")
			{
				existing = prompt;
				break;
			}
		bool isVehicleSeat = string.Equals(RobloxSourceClass, "VehicleSeat", StringComparison.OrdinalIgnoreCase);
		if (existing != null)
		{
            existing.Enabled = isVehicleSeat && CanPlayerSit && !RobloxDisabled && RobloxOccupant == null;
			return;
		}
        if (!isVehicleSeat || !CanPlayerSit || RobloxDisabled || RobloxOccupant != null)
			return;

		InteractionPrompt createdPrompt = New<InteractionPrompt>(this);
		createdPrompt.Name = "VehicleEntryPrompt";
		createdPrompt.RobloxSourceClass = "ProximityPrompt";
		createdPrompt.Title = "Drive";
		createdPrompt.Subtitle = "Enter vehicle";
		createdPrompt.HoldDuration = 0;
		createdPrompt.MaxDistance = 8;
		// The marker is drawn above the enclosed seat. The server still enforces
		// the short interaction radius; the chassis itself must not hide it.
		createdPrompt.RequiresLineOfSight = false;
		createdPrompt.Position = GDNode3D.GlobalPosition + GDNode3D.GlobalBasis.Y.Normalized() * 3.5f;
		createdPrompt.Interacted.Connect(value =>
		{
			if (value is Player player && Root.Network.IsServer && CanPlayerSit && !RobloxDisabled
                && RobloxOccupant == null && !player.IsSitting && !player.IsDeleted)
				player.Sit(this);
		});
	}

	// Instance dispatches both Seat and Part hooks explicitly.
	internal new void OnRobloxSourceClassChanged()
	{
		_browserWheelRigCacheExpiresAt = 0;
		if (Root?.Network?.IsServer != true) return;
		EnsureVehicleEntryPrompt();
		Weld.RequestVehicleAssemblyRefresh();
	}

	public override void PreDelete()
	{
		ReleaseBrowserWheelQueries();
		// A deleted seat no longer produces contact or transform updates, so clear
		// its authoritative occupant now instead of leaving IsSitting latched.
		if (Root?.Network?.IsServer == true && Occupant is NPC occupant)
			occupant.ReleaseDeletedSeat(this);
        if (_standaloneOccupant is { IsDeleted: false } standalone) standalone.Sit = false;
		base.PreDelete();
	}

	private void ReleaseBrowserWheelQueries()
	{
		var query = _browserWheelQuery;
		_browserWheelQuery = null;
		var excluded = _browserWheelExcluded;
		_browserWheelExcluded = null!;
		query?.Dispose();
		if (excluded != null) ((Godot.Collections.Array)excluded).Dispose();
	}

	internal void InvokeSat(NPC npc)
	{
		Sat.Invoke(npc);
	}

	internal void InvokeVacated(NPC npc)
	{
		SetBrowserControls(0, 0);
		Vacated.Invoke(npc);
	}

	internal void SetBrowserControls(float throttle, float steer)
	{
		RobloxThrottleFloat = throttle;
		RobloxSteerFloat = steer;
	}

	internal void ProcessBrowserDrive(double delta)
	{
		// The former browser fallback runs exactly once, on the native body.
		// Roblox vehicle scripts still observe native Throttle/Steer changes.
		Physical owner = VehicleWeldAssembly.GetRoot(this) ?? PhysicalRoot ?? this;
		if (!Root.Network.IsServer || !string.Equals(RobloxSourceClass, "VehicleSeat", StringComparison.OrdinalIgnoreCase) || owner.Anchored
			|| owner.GDNode is not Godot.RigidBody3D body || body.Freeze) return;
		if (!float.IsFinite(_robloxMaxSpeed) || !float.IsFinite(_robloxTorque)
			|| !float.IsFinite(_robloxTurnSpeed)) return;
		var forward = (-GDNode3D.GlobalBasis.Z).Slide(Godot.Vector3.Up);
		if (forward.LengthSquared() < 0.0001f) return;
		forward = forward.Normalized();
		float speed = body.LinearVelocity.Dot(forward);
		bool occupied = Occupant != null;
		// A welded assembly may expose several VehicleSeats. Exactly one occupied
		// seat should own the native browser motor for this physics step.
		if (occupied && !VehicleWeldAssembly.IsActiveDriverSeat(this)) return;
		bool supported = TryGetWheelGround(out Godot.Vector3 supportNormal, out int wheelContactCount, out bool hasWheelRig);
		if (TraceBrowserDrive && occupied && Godot.Time.GetTicksMsec() >= _nextBrowserDriveTraceAt)
		{
			_nextBrowserDriveTraceAt = Godot.Time.GetTicksMsec() + 1000;
			Godot.GD.Print($"NEXUS_VEHICLE_DRIVE seat={Name} id={NetworkedObjectID} owner={owner.Name} throttle={_robloxThrottleFloat} steer={_robloxSteerFloat} speed={speed} maxSpeed={_robloxMaxSpeed} torque={_robloxTorque} wheelContacts={wheelContactCount}/{_browserWheelParts.Length} supported={supported} mass={body.Mass} pose={body.GlobalPosition}");
		}
		if (supported)
		{
			Godot.Vector3 driveForce = Polytoria.Shared.VehicleDriveForces.Linear(forward, body.LinearVelocity,
				body.Mass, occupied ? _robloxThrottleFloat : 0,
				Polytoria.Shared.VehicleDriveForces.StudSpeedToWorld(_robloxMaxSpeed), _robloxTorque,
				grounded: true, supportNormal: supportNormal);
			// The chassis motor only runs while at least two tire probes see a
			// supporting surface. Projecting forward onto that surface lets the car
			// climb ramps without granting it thrust while airborne.
			body.ApplyCentralForce(driveForce);
			// Ease over only shallow, walkable steps while the driven wheels still
			// have support. A vertical wall or airborne wheel never receives lift.
			if (occupied && hasWheelRig && _robloxThrottleFloat > 0.05f
				&& speed > -0.25f && speed < 3.0f
				&& body.LinearVelocity.Y < 3.0f)
			{
				float curbLift = GetWheelCurbAssistForce(forward, body, wheelContactCount >= 2);
				if (curbLift > 0) body.ApplyCentralForce(Godot.Vector3.Up * curbLift);
			}
		}
		else if (!hasWheelRig)
		{
			// Keep non-wheel VehicleSeat uses (boats, aircraft, scripted platforms)
			// on their existing motor path. A detected wheel vehicle never gets this
			// airborne fallback.
			body.ApplyCentralForce(Polytoria.Shared.VehicleDriveForces.Linear(forward, body.LinearVelocity,
				body.Mass, occupied ? _robloxThrottleFloat : 0,
				Polytoria.Shared.VehicleDriveForces.StudSpeedToWorld(_robloxMaxSpeed), _robloxTorque));
		}
		// Roblox +X (right) maps to native -X. Reflect the yaw torque too.
		if (occupied && (!hasWheelRig || wheelContactCount > 0)) body.ApplyTorque(Polytoria.Shared.VehicleDriveForces.Steering(
			body.GetInverseInertiaTensor(), body.AngularVelocity, speed, _robloxSteerFloat,
			_robloxTurnSpeed, _robloxTorque, (float)delta));
	}

	private bool TryGetWheelGround(out Godot.Vector3 supportNormal, out int contactCount, out bool hasWheelRig)
	{
		supportNormal = Godot.Vector3.Zero;
		contactCount = 0;
		RefreshBrowserWheelRigCache();
		Part[] wheels = _browserWheelParts;
		hasWheelRig = _browserHasWheelRig;
		if (!hasWheelRig || Root?.World3D == null) return false;

		foreach (Part wheel in wheels)
		{
			if (wheel.IsDeleted || !Godot.GodotObject.IsInstanceValid(wheel.GDNode3D)
				|| !wheel.CanCollide || wheel.CollisionMask == 0 || !wheel.GDNode3D.IsInsideTree()) continue;
			float radius = VehicleSupportGeometry.ProbeRadius(wheel.Size, wheel.GDNode3D.GlobalBasis, Godot.Vector3.Up);
			if (!float.IsFinite(radius) || radius <= 0) continue;
			Godot.Vector3 origin = wheel.GDNode3D.GlobalPosition;
			Godot.PhysicsRayQueryParameters3D query = _browserWheelQuery ??=
				Godot.PhysicsRayQueryParameters3D.Create(origin, origin - Godot.Vector3.Up * (radius + 0.2f));
			query.From = origin;
			query.To = origin - Godot.Vector3.Up * (radius + 0.2f);
			query.Exclude = _browserWheelExcluded;
			query.CollisionMask = wheel.CollisionMask;
			query.CollideWithAreas = false;
			query.CollideWithBodies = true;
			using Godot.Collections.Dictionary hit = Root.World3D.DirectSpaceState.IntersectRay(query);
			if (hit.Count == 0) continue;
			Godot.Vector3 normal = ((Godot.Vector3)hit["normal"]).Normalized();
			// Side walls are not tire support. Allow steep ramps while rejecting
			// near-vertical surfaces that happen to cross the probe ray.
			if (normal.Dot(Godot.Vector3.Up) < 0.5f) continue;
			supportNormal += normal;
			contactCount++;
		}
		if (contactCount > 0) supportNormal = supportNormal.Normalized();
		return contactCount >= 2;
	}

	private float GetWheelCurbAssistForce(Godot.Vector3 forward, Godot.RigidBody3D body, bool grounded)
	{
		if (!grounded || _browserWheelParts.Length < 2 || Root?.World3D == null) return 0;
		const float maxStep = 0.5f;
		const float tolerance = 0.1f;
		var space = Root.World3D.DirectSpaceState;
		float gravity = Root.Environment?.Gravity.Length() ?? 196.2f;
		float frontProjection = float.NegativeInfinity;
		foreach (Part wheel in _browserWheelParts)
			if (!wheel.IsDeleted && Godot.GodotObject.IsInstanceValid(wheel.GDNode3D)
				&& wheel.GDNode3D.IsInsideTree())
				frontProjection = Godot.Mathf.Max(frontProjection, wheel.GDNode3D.GlobalPosition.Dot(forward));
		if (!float.IsFinite(frontProjection)) return 0;

		float assist = 0;
		foreach (Part wheel in _browserWheelParts)
		{
			if (wheel.IsDeleted || !Godot.GodotObject.IsInstanceValid(wheel.GDNode3D)
				|| !wheel.CanCollide || wheel.CollisionMask == 0 || !wheel.GDNode3D.IsInsideTree()) continue;
			var wheelPose = wheel.GDNode3D.GlobalTransform;
			if (frontProjection - wheelPose.Origin.Dot(forward) > 0.4f) continue;
			float radius = Polytoria.Shared.VehicleSupportGeometry.ProbeRadius(
				wheel.Size, wheelPose.Basis, Godot.Vector3.Up);
			if (!float.IsFinite(radius) || radius <= 0) continue;
			var currentOrigin = wheelPose.Origin + Godot.Vector3.Up * (radius + tolerance);
			var currentEnd = wheelPose.Origin - Godot.Vector3.Up * (radius + tolerance);
			using var currentQuery = Godot.PhysicsRayQueryParameters3D.Create(currentOrigin, currentEnd, wheel.CollisionMask);
			currentQuery.Exclude = _browserWheelExcluded;
			currentQuery.CollideWithAreas = false;
			using var currentHit = space.IntersectRay(currentQuery);
			if (!currentHit.TryGetValue("position", out var currentPosition)
				|| !currentHit.TryGetValue("normal", out var currentNormal)
				|| ((Godot.Vector3)currentNormal).Dot(Godot.Vector3.Up) < 0.5f) continue;

			float ground = ((Godot.Vector3)currentPosition).Y;
			var probeHeight = Godot.Vector3.Up * (radius + maxStep + tolerance);
			// Sample from the contact patch out to the tire's leading edge so a
			// narrow curb doesn't fall between the tire and a distant probe.
			const int probeCount = 6;
			for (int probe = 1; probe <= probeCount; probe++)
			{
				var probeBase = wheelPose.Origin + forward * ((radius + tolerance) * probe / probeCount);
				currentQuery.From = probeBase + probeHeight;
				currentQuery.To = probeBase - probeHeight;
				using var hit = space.IntersectRay(currentQuery);
				if (!hit.TryGetValue("position", out var position) || !hit.TryGetValue("normal", out var normal)
					|| ((Godot.Vector3)normal).Dot(Godot.Vector3.Up) < 0.5f) continue;
				float rise = ((Godot.Vector3)position).Y - ground;
				if (rise <= 0.001f) continue;
				assist += VehicleSupportGeometry.CurbAssistForce(body.Mass * 0.5f, rise, maxStep, gravity, grounded: true);
				break;
			}
		}
		// Two front wheels may contribute, with a strict whole-chassis lift cap.
		return Godot.Mathf.Min(assist, body.Mass * gravity * 1.1f);
	}

	internal void AddVehicleGroundExclusions(Godot.Collections.Array<Godot.Rid> exclusions)
	{
		RefreshBrowserWheelRigCache();
		foreach (Godot.Rid rid in _browserWheelExcluded)
			if (rid.IsValid && !exclusions.Contains(rid)) exclusions.Add(rid);
	}

	private void RefreshBrowserWheelRigCache()
	{
		ulong now = Godot.Time.GetTicksMsec();
		if (now < _browserWheelRigCacheExpiresAt) return;
		_browserWheelRigCacheExpiresAt = now + BrowserWheelRigCacheDurationMs;

		Physical assemblyKey = VehicleWeldAssembly.GetRoot(this) ?? this;
		SharedBrowserWheelRig assemblyCache = SharedBrowserAssemblyWheelRigs.GetValue(assemblyKey, static _ => new());
		if (now >= assemblyCache.ExpiresAt) RefreshSharedAssemblyWheelRig(assemblyKey, assemblyCache, now);
		List<Part> wheelCandidates = [.. assemblyCache.Wheels];
		Godot.Rid[]? sharedExcluded = assemblyCache.HasWheelRig ? assemblyCache.Excluded : null;
		for (Instance? ancestor = this; wheelCandidates.Count < 2 && ancestor != null; ancestor = ancestor.Parent)
		{
			if (ancestor is not Model model) continue;
			SharedBrowserWheelRig cache = SharedBrowserWheelRigs.GetValue(model, static _ => new());
			if (now >= cache.ExpiresAt) RefreshSharedBrowserWheelRig(model, cache, now);
			if (!cache.HasWheelRig) continue;
			wheelCandidates = [.. cache.Wheels];
			sharedExcluded = [.. cache.Excluded.Concat(assemblyCache.Excluded).Distinct()];
			break;
		}

		_browserWheelParts = [.. wheelCandidates];
		_browserHasWheelRig = wheelCandidates.Count >= 2;
		var previousExcluded = _browserWheelExcluded;
		_browserWheelExcluded = [];
		((Godot.Collections.Array)previousExcluded).Dispose();
		if (!_browserHasWheelRig) return;

		HashSet<Godot.Rid> excludedRids = [];
		if (sharedExcluded != null)
		{
			foreach (Godot.Rid rid in sharedExcluded)
				if (rid.IsValid && excludedRids.Add(rid)) _browserWheelExcluded.Add(rid);
		}
		else
			foreach (Physical part in VehicleWeldAssembly.GetMembers(assemblyKey)) AddExcluded(part);
		AddExcluded(this);

		void AddExcluded(Physical part)
		{
			Godot.Rid rid = part.GetRid();
			if (rid.IsValid && excludedRids.Add(rid)) _browserWheelExcluded.Add(rid);
		}
	}

	private static void RefreshSharedBrowserWheelRig(Model model, SharedBrowserWheelRig cache, ulong now)
	{
		Instance[] descendants = model.GetDescendants();
		cache.Wheels = descendants.OfType<Part>()
			.Where(part => !part.IsDeleted && string.Equals(part.Name, "Wheel", StringComparison.OrdinalIgnoreCase)).ToArray();
		cache.HasWheelRig = cache.Wheels.Length >= 2;
		cache.Excluded = cache.HasWheelRig
			? descendants.OfType<Physical>().Select(part => part.GetRid()).Where(rid => rid.IsValid).Distinct().ToArray()
			: [];
		cache.ExpiresAt = now + BrowserWheelRigCacheDurationMs;
	}

	private static void RefreshSharedAssemblyWheelRig(Physical root, SharedBrowserWheelRig cache, ulong now)
	{
		Physical[] members = VehicleWeldAssembly.GetMembers(root).ToArray();
		cache.Wheels = members.OfType<Part>()
			.Where(part => !part.IsDeleted && string.Equals(part.Name, "Wheel", StringComparison.OrdinalIgnoreCase)).ToArray();
		cache.HasWheelRig = cache.Wheels.Length >= 2;
		cache.Excluded = members.Select(part => part.GetRid()).Where(rid => rid.IsValid).Distinct().ToArray();
		cache.ExpiresAt = now + BrowserWheelRigCacheDurationMs;
	}

	public override void PhysicsProcess(double delta)
	{
		base.PhysicsProcess(delta);
		Physical? assemblyRoot = VehicleWeldAssembly.GetRoot(this);
		bool occupied = Occupant != null;
		// Browser occupants already drive from the player input bridge, including
		// while this body's managed physics callback is asleep. Never apply the
		// same motor forces a second time from the seat callback.
		bool browserDriven = Occupant is Player browserPlayer
			&& Root.Network.IsHannabonBrowserPeer(browserPlayer.PeerID);
		// Exactly the active occupied seat drives. When nobody is seated, keep
		// neutral braking on the assembly root only; otherwise follower seats can
		// issue a second motor tick against the same chassis.
		bool idleDriveOwner = assemblyRoot == null
			|| (assemblyRoot == this && VehicleWeldAssembly.ShouldApplyIdleDrive(this,
				VehicleWeldAssembly.HasOccupiedVehicleSeat(this)));
		if (VehicleWeldAssembly.ShouldRunDriveTick(occupied,
			VehicleWeldAssembly.IsActiveDriverSeat(this), idleDriveOwner, browserDriven))
			ProcessBrowserDrive(delta);
	}

	private void OnSeatTouched(Physical hit)
	{
        if (RobloxDisabled || Occupant != null || _standaloneOccupant is { IsDeleted: false })
		{
			return;
		}
		if (hit is Player plr)
		{
			if (!plr.CanTouchSit(this)) return;
			if (!CanPlayerSit) { return; }
			if (plr.IsSitting) { return; }
			plr.Sit(this);
		}
		else if (hit is NPC npc)
		{
			if (!npc.CanTouchSit(this)) return;
			if (!CanNPCSit) { return; }
			if (npc.IsSitting) { return; }
			npc.Sit(this);
		}
        else if (CanNPCSit && Root.IsLegacyWorld)
        {
            for (Instance? ancestor = hit.Parent; ancestor != null && ancestor is not Environment; ancestor = ancestor.Parent)
                if (ancestor is Model model && model.FindChild<RobloxHumanoid>("Humanoid") is { } humanoid)
                { humanoid.TrySitStandalone(this); break; }
        }
	}
}
