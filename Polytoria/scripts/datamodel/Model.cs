// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Datamodel.Interfaces;
using Godot;
using Polytoria.Compatibility.Roblox;
using Polytoria.Scripting.Datatypes;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Model : Dynamic, IGroup
{
	private Physical? _primaryPart;
	[Editable, ScriptProperty, SyncVar(ServerOnly = true)]
	public Physical? PrimaryPart
	{
		get => _primaryPart;
		set
		{
			if (ReferenceEquals(_primaryPart, value)) return;
			_primaryPart = value;
			OnPropertyChanged();
		}
	}

	private Physical? LivePrimaryPart => PrimaryPart is { IsDeleted: false } part && part.IsDescendantOf(this) ? part : null;
	private Physical? ReferencePart => LivePrimaryPart ?? GetDescendants().OfType<Physical>().FirstOrDefault();
	private Transform3D? _worldPivotOffset;

	// The serialized value is a world frame. Store the runtime offset in model
	// space so moving an ancestor updates the pivot without moving it when a
	// descendant part is repositioned on its own.
	[Editable, SyncVar(ServerOnly = true)]
	public Transform3D RobloxWorldPivotNative
	{
		get => _worldPivotOffset is { } offset ? (GetGlobalTransform() * offset).Orthonormalized() : default;
		set
		{
			if (value == default) _worldPivotOffset = null;
			else
			{
				if (!value.IsFinite() || MathF.Abs(value.Basis.Determinant()) <= 0.000001f)
					throw new ArgumentException("Model pivot must be a finite frame.");
				_worldPivotOffset = GetGlobalTransform().AffineInverse() * value.Orthonormalized();
			}
			OnPropertyChanged();
		}
	}

	[ScriptLegacyProperty("WorldPivot")]
	public RobloxCFrame RobloxWorldPivot
	{
		get => RobloxCFrame.FromGodot(WorldPivotWithoutPrimaryPart());
		set
		{
			ArgumentNullException.ThrowIfNull(value);
			RobloxWorldPivotNative = value.ToGodot();
		}
	}

	[ScriptLegacyMethod("MoveTo")]
	public void RobloxMoveTo(PTVector3 position)
	{
		Vector3 destination = RobloxCFrame.ToGodot(position.vector);
		if (!destination.IsFinite()) throw new ArgumentException("MoveTo requires a finite Vector3");
		Transform3D transform = GetGlobalTransform();
		Vector3 reference = ReferencePart?.Position ?? transform.Origin;
		// Roblox MoveTo resets model rotation. TranslateBy retains it.
		Basis basis = Basis.Identity.Scaled(transform.Basis.Scale);
		Vector3 localReference = transform.AffineInverse() * reference;
		Transform3D requested = new(basis, destination - basis * localReference);
		Transform3D placed = LiftMoveToAboveObstructions(requested);
		if (GetChildren().OfType<RobloxHumanoid>().Any()
			&& System.Environment.GetEnvironmentVariable("HANNABON_NEXUS_CAPTURE_VISUALS") == "1")
			GD.Print($"HUMANOID_MODEL_PLACEMENT model={LuaPath} target={destination} requested={requested.Origin} placed={placed.Origin} bounds={CalculateBounds()}");
		ApplyRobloxModelPose(placed);
		if (AutoUpdateNetTransform) UpdateNetTransformReliable();
		OnPropertyChanged(nameof(Position));
	}

	[ScriptLegacyMethod("moveTo")]
	public void RobloxMoveToLower(PTVector3 position) => RobloxMoveTo(position);

	[ScriptLegacyMethod("TranslateBy")]
	public void RobloxTranslateBy(PTVector3 offset)
	{
		Vector3 translation = RobloxCFrame.ToGodot(offset.vector);
		if (!translation.IsFinite()) throw new ArgumentException("TranslateBy requires a finite Vector3");
		Position += translation;
	}

	[ScriptLegacyMethod("GetPrimaryPartCFrame")]
	public RobloxCFrame RobloxGetPrimaryPartCFrame() => LivePrimaryPart?.RobloxCFrame
		?? throw new InvalidOperationException("Model has no descendant PrimaryPart");

	[ScriptLegacyMethod("SetPrimaryPartCFrame")]
	public void RobloxSetPrimaryPartCFrame(RobloxCFrame target)
	{
		Transform3D current = RobloxGetPrimaryPartCFrame().ToGodot();
		ApplyRobloxModelPose(target.ToGodot() * current.AffineInverse() * GetGlobalTransform());
		if (AutoUpdateNetTransform) UpdateNetTransformReliable();
		OnPropertyChanged(nameof(Position));
	}

	[ScriptLegacyMethod("PivotTo")]
	public void RobloxPivotTo(RobloxCFrame target)
	{
		ArgumentNullException.ThrowIfNull(target);
		if (LivePrimaryPart is Physical part) RobloxSetPrimaryPartCFrame(Polytoria.Compatibility.Roblox.RobloxCFrame.MulFrame(target, Polytoria.Compatibility.Roblox.RobloxCFrame.Inverse(part.RobloxPivotOffset)));
		else
		{
			Transform3D current = GetGlobalTransform();
			Transform3D pivot = WorldPivotWithoutPrimaryPart();
			bool establishesWorldPivot = !_worldPivotOffset.HasValue;
			_worldPivotOffset ??= current.AffineInverse() * pivot;
			ApplyRobloxModelPose(target.ToGodot() * pivot.AffineInverse() * current);
			if (AutoUpdateNetTransform) UpdateNetTransformReliable();
			OnPropertyChanged(nameof(Position));
			if (establishesWorldPivot) OnPropertyChanged(nameof(RobloxWorldPivotNative));
		}
	}

	private void ApplyRobloxModelPose(Transform3D target)
	{
		Transform3D delta = target * GetGlobalTransform().AffineInverse();
		// Moving a model also teleports its bodies. The scene-tree transform
		// alone can leave a live rigid body at its previous physics-server pose.
		var parts = GetDescendants().OfType<Physical>()
			.Where(part => !part.IsDeleted)
			.Select(part => (Part: part, Pose: delta * part.GetGlobalTransform()))
			.ToArray();
		SetGlobalTransform(target);
		foreach (var (part, pose) in parts)
		{
			if (part.IsDeleted || !part.IsDescendantOf(this)) continue;
			part.SetGlobalTransform(pose);
			part.ForceUpdateTransform();
		}
	}

	[ScriptLegacyMethod("GetPivot")]
	public RobloxCFrame RobloxGetPivot() => LivePrimaryPart?.RobloxGetPivot() ?? RobloxWorldPivot;

	private Transform3D WorldPivotWithoutPrimaryPart()
	{
		if (_worldPivotOffset.HasValue) return RobloxWorldPivotNative;
		var (frame, box) = CalculateRobloxBounds(usePrimaryPart: false);
		return new(frame.Basis, frame * box.GetCenter());
	}

	[ScriptLegacyMethod("GetBoundingBox", ConvertParamsToGD = false)]
	public object?[] RobloxGetBoundingBox()
	{
		var (frame, box) = CalculateRobloxBounds();
		return [RobloxCFrame.FromGodot(new Transform3D(frame.Basis, frame * box.GetCenter())), PTVector3.FromGDClass(box.Size)];
	}

	[ScriptLegacyMethod("GetExtentsSize")]
	public PTVector3 RobloxGetExtentsSize() => PTVector3.FromGDClass(CalculateRobloxBounds().Box.Size);

	private (Transform3D Frame, Aabb Box) CalculateRobloxBounds(bool usePrimaryPart = true)
	{
		Transform3D frame = usePrimaryPart && LivePrimaryPart is Physical primary ? primary.RobloxGetPivot().ToGodot()
			: _worldPivotOffset.HasValue ? RobloxWorldPivotNative : GetGlobalTransform();
		frame.Basis = frame.Basis.Orthonormalized();
		Transform3D inverse = frame.AffineInverse();
		Aabb? bounds = null;
		foreach (Instance descendant in GetDescendants())
		{
			if (descendant is not Physical part || part.IsDeleted || !part.LegacyIsA("BasePart")) continue;
			Transform3D relative = inverse * part.GetGlobalTransform();
			for (int corner = 0; corner < 8; corner++)
			{
				Vector3 point = relative * new Vector3((corner & 1) == 0 ? -.5f : .5f,
					(corner & 2) == 0 ? -.5f : .5f, (corner & 4) == 0 ? -.5f : .5f);
				bounds = bounds.HasValue ? bounds.Value.Expand(point) : new Aabb(point, Vector3.Zero);
			}
		}
		return (frame, bounds ?? new Aabb(Vector3.Zero, Vector3.Zero));
	}

	[ScriptLegacyMethod("GetModelCFrame")]
	public RobloxCFrame RobloxGetModelCFrame() => RobloxGetPivot();

	[ScriptLegacyMethod("GetModelSize")]
	public PTVector3 RobloxGetModelSize() => PTVector3.FromGDClass(CalculateBounds().Size);

	private Transform3D LiftMoveToAboveObstructions(Transform3D requested)
	{
		if (Root == null) return requested;
		// Placement uses Roblox BaseParts, like GetBoundingBox. Presentation
		// helpers can have unrelated bounds at world origin; including those
		// stretches a stored rig across the map and lifts it onto distant roofs.
		var (boundsFrame, physicalBounds) = CalculateRobloxBounds();
		Aabb current = boundsFrame * physicalBounds;
		Transform3D delta = requested * GetGlobalTransform().AffineInverse();
		// MoveTo can reset rotation, so translating the old box is insufficient.
		Aabb candidate = new(delta * current.GetEndpoint(0), Vector3.Zero);
		for (int corner = 1; corner < 8; corner++)
			candidate = candidate.Expand(delta * current.GetEndpoint(corner));
		Instance[] descendants = GetDescendants();
		HashSet<Instance> own = new(descendants) { this };
		// Storage templates and noncolliding markers cannot obstruct a spawn.
		// Capture bounds once; upward adjustment does not move the obstacles.
		List<Aabb> obstacleBounds = [];
		foreach (Instance descendant in Root.GetDescendants())
		{
			if (descendant is not Physical obstacle || own.Contains(obstacle) || obstacle.IsDeleted ||
				obstacle.IsHidden || obstacle.IsInTemporary || obstacle.CollisionLayers == 0 ||
				!(obstacle.OverrideCanCollide ? obstacle.OverrideCanCollideTo : obstacle.CanCollide)) continue;
			// Descendant geometry can extend far beyond the body that actually
			// collides. Only use the physical part's own extent for placement.
			obstacleBounds.Add(obstacle is Part part ? part.GetSelfBound() : obstacle.CalculateBounds());
		}
		for (int pass = 0; pass < 32; pass++)
		{
			float lift = 0;
			foreach (Aabb other in obstacleBounds)
			{
				if (!candidate.Intersects(other)) continue;
				lift = Math.Max(lift, other.End.Y - candidate.Position.Y + 0.01f);
			}
			if (lift <= 0) break;
			candidate.Position += Vector3.Up * lift;
			requested.Origin += Vector3.Up * lift;
		}
		return requested;
	}
}
