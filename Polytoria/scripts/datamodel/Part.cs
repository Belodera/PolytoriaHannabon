// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Utils;
using Polytoria.Attributes;
using Polytoria.Shared;
using Polytoria.Compatibility.Roblox;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System;
using System.Text.Json;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Part : Entity
{
	private MeshInstance3D? _mesh;
	private Node3D? _robloxMeshVisual;
	private List<Material>? _robloxMeshMaterials;
	private string _robloxMeshId = "";
	private string _robloxTextureId = "";
	private Vector3 _robloxVertexColor = Vector3.One;
	private int _robloxMeshType;
	private string _lastMissingMeshId = "";
	private string _lastMissingTextureId = "";
	private CollisionShape3D _collider = null!;
	private List<CollisionShape3D>? _trussColliders;
	private (Vector3 Size, string Style)? _trussMeshGeometry;
	private (Vector3 Size, string Style)? _trussCollisionGeometry;
	private List<CollisionShape3D>? _primitiveColliders;
	private Material _meshMaterial = null!;
	private Material? _separateColorSource;
	private ShaderMaterial? _separateColorMaterial;
	private Color? _appliedSeparateColor;
	private ShapeEnum _shape;
	private PartMaterialEnum _material;
	private Color _color = new(1, 1, 1);
	private bool _isSeparateMesh = false;
	private bool _castShadows;
	private bool _robloxAllowTeamChangeOnTouch;
	private bool _robloxSpawnTouchConnected;
	private float _robloxSpawnDuration = 10;
	private bool _robloxNeutral = true;
	private RobloxBrickColor _robloxSpawnTeamColor = RobloxBrickColor.White;

	[Editable, ScriptLegacyProperty("AllowTeamChangeOnTouch")]
	public bool RobloxAllowTeamChangeOnTouch { get => _robloxAllowTeamChangeOnTouch; set { _robloxAllowTeamChangeOnTouch = value; OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("Duration")]
	public float RobloxSpawnDuration { get => _robloxSpawnDuration; set { if (!float.IsFinite(value)) return; _robloxSpawnDuration = System.Math.Max(0, value); OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("Neutral")]
	public bool RobloxNeutral { get => _robloxNeutral; set { _robloxNeutral = value; OnPropertyChanged(); } }
	[ScriptLegacyProperty("TeamColor")]
	public RobloxBrickColor RobloxSpawnTeamColor { get => _robloxSpawnTeamColor; set { _robloxSpawnTeamColor = value ?? RobloxBrickColor.White; OnPropertyChanged(); } }
	[Editable] public int RobloxSpawnTeamColorNumber { get => RobloxSpawnTeamColor.Number; set => RobloxSpawnTeamColor = RobloxBrickColor.New(value); }

	private Transform3D _primitiveCollisionPose = Transform3D.Identity;
	private Node3D? _primitiveCollisionLink;

	internal Shape3D ColliderShape => _collider.Shape;
	public event Action? ShapeChanged;
	internal bool IsRobloxWaterVolume => RobloxRawPropertiesContainWater;

	public bool IsMeshSeparated => _isSeparateMesh;
	public int BridgeID = -1;

	public override void EnterTree()
	{
		Instance? current = Parent;
		while (current != null)
		{
			if (current is UIViewport)
			{
				OverrideNoMultiMesh = true;
				CreateSeparateMesh();
			}
			current = current.Parent;
		}

		Root?.Bridge?.MarkDirty(this);

		base.EnterTree();
		UpdateRobloxSpawnTouchConnection();
	}

	public override void ExitTree()
	{
		DisconnectRobloxSpawnTouch();
		base.ExitTree();
	}

	public override void Init()
	{
		base.Init();
		GDNode3D.AddChild(_collider = new(), false, Node.InternalMode.Back);

		if (OS.HasFeature("debug-face"))
		{
			RayCast3D raycast = new()
			{
				TargetPosition = new(0, 0, 2)
			};
			GDNode3D.AddChild(raycast);
		}

		Shape = this is Truss ? ShapeEnum.Truss : ShapeEnum.Brick;
		UpdateRobloxSpawnTouchConnection();
	}

	internal void OnRobloxSourceClassChanged() => UpdateRobloxSpawnTouchConnection();

	private void UpdateRobloxSpawnTouchConnection()
	{
		bool shouldConnect = InvokedEntry && !IsDeleted && GDNode3D?.IsInsideTree() == true &&
			RobloxSourceClass == "SpawnLocation" && Root?.Network?.IsServer == true;
		if (shouldConnect == _robloxSpawnTouchConnected) return;
		if (shouldConnect)
		{
			Touched.Connect(OnRobloxSpawnTouched);
			_robloxSpawnTouchConnected = true;
		}
		else
		{
			DisconnectRobloxSpawnTouch();
		}
	}

	private void DisconnectRobloxSpawnTouch()
	{
		if (!_robloxSpawnTouchConnected) return;
		Touched.Disconnect(OnRobloxSpawnTouched);
		_robloxSpawnTouchConnected = false;
	}

	public override void PreDelete()
	{
		_separateColorMaterial?.Dispose();
		_separateColorMaterial = null;
		_separateColorSource = null;
		_resolvedVariantDefinition=null;_resolvedVariantMaterial=null;_meshMaterial=null!;_robloxMeshMaterials = null;
		DisconnectRobloxSpawnTouch();
		if (_robloxMeshVisual != null && GodotObject.IsInstanceValid(_robloxMeshVisual)) _robloxMeshVisual.QueueFree();
		ClearTrussColliders();
		ClearPrimitiveColliders();
		RemoveCollisionShape(_collider);
		base.PreDelete();
	}

	private void OnRobloxSpawnTouched(Physical physical)
	{
		if (!IsSpawn || !_robloxAllowTeamChangeOnTouch || physical is not Player player || player.IsDead || player.Health <= 0) return;
		Team? team = Root.Teams.GetChildren().OfType<Team>().FirstOrDefault(candidate => !candidate.IsDeleted && candidate.RobloxTeamColor.Number == _robloxSpawnTeamColor.Number);
		if (team != null) player.Team = team;
	}

	public override void Ready()
	{
		UpdateRobloxMass();
		// Roblox water is a volume, not a solid part. Preserve the source
		// CanCollide property for scripts while disabling physical collision.
		if (IsRobloxWaterVolume)
		{
			OverrideCanCollide = true;
			OverrideCanCollideTo = false;
		}
		if (_collider.Shape == null) UpdateShape();
		else
		{
			UpdateMeshSize();
			ApplyCanonicalR6DisplayMesh();
		}
		UpdateCollision();

		base.Ready();
	}

	internal static bool ContainsRobloxWaterMaterial(string? rawPropertiesJson)
	{
		// JSON can spell the material name with Unicode escapes.
		if (rawPropertiesJson == null || (!rawPropertiesJson.Contains("Water", StringComparison.OrdinalIgnoreCase)
			&& !rawPropertiesJson.Contains("\\u", StringComparison.Ordinal))) return false;

		try
		{
			using JsonDocument document = JsonDocument.Parse(rawPropertiesJson);
			if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
			foreach (JsonProperty property in document.RootElement.EnumerateObject())
				if (property.Name.Equals("Material", System.StringComparison.OrdinalIgnoreCase)
					&& ContainsRobloxWaterMaterial(property.Value)) return true;
			return false;
		}
		catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
		{
			// Keep malformed source metadata available to scripts and editors.
			return false;
		}
	}

	private static bool ContainsRobloxWaterMaterial(JsonElement value)
	{
		if (value.ValueKind == JsonValueKind.String)
		{
			string material = value.GetString() ?? "";
			int separator = material.LastIndexOf('.');
			return material.AsSpan(separator + 1).Equals("Water", StringComparison.OrdinalIgnoreCase);
		}
		if (value.ValueKind == JsonValueKind.Object)
			foreach (JsonProperty property in value.EnumerateObject())
				if (ContainsRobloxWaterMaterial(property.Value)) return true;
		return false;
	}

	public void CreateSeparateMesh()
	{
		if (_isSeparateMesh)
		{
			return;
		}
		_isSeparateMesh = true;
		if (Root != null && Root.Bridge != null)
		{
			Root.Bridge.SeparatedPartCount++;
		}
		GDNode3D.AddChild(_mesh = new(), false);
		UpdateMeshSize(syncColliders: false);
		if (_shape == ShapeEnum.Truss) UpdateTrussGeometry(updateCollision: false);
		else _mesh.Mesh = Globals.LoadShape(_shape.ToString()).Item1;
		ApplyCanonicalR6DisplayMesh();

		_meshMaterial = Globals.LoadMaterial(_material, Color.A);
		_mesh.MaterialOverride = _meshMaterial;

		UpdateColor();
		UpdateShadow();
		UpdateRobloxMeshVisual();
	}

	internal override void OnNodeSizeChanged(Vector3 newSize)
	{
		UpdateRobloxMass();
		UpdateMeshSize();
		ShapeChanged?.Invoke();
		if (_shape == ShapeEnum.Truss) UpdateTrussGeometry();
		base.OnNodeSizeChanged(newSize);
	}

	public override float RobloxGetMass() => string.IsNullOrEmpty(RobloxSourceClass)
		? base.RobloxGetMass() : RobloxPartMass.Compute(NodeSize, (int)_shape, RobloxDensity);

	private void UpdateRobloxMass()
	{
		if (string.IsNullOrEmpty(RobloxSourceClass) || GDNode is not Godot.RigidBody3D body) return;
		float mass = RobloxGetMass();
		if (!VehicleWeldAssembly.UpdateMass(this, mass)) body.Mass = mass;
	}

	private Vector3 UpdateMeshSize(RobloxMeshModifier? departingModifier = null, bool syncColliders = true)
	{
		bool horizontalCylinder = IsRobloxPartCylinderAlongX(departingModifier);
		Vector3 rotation = horizontalCylinder ? new Vector3(0, 0, Mathf.Pi * 0.5f) : Vector3.Zero;
		if (_mesh != null)
		{
			Vector3 size = NodeSize * _robloxMeshScale;
			_mesh.Scale = _shape == ShapeEnum.Truss
				? Vector3.One
				: horizontalCylinder ? new Vector3(size.Y, size.X, size.Z) : size;
			_mesh.Rotation = rotation;
			_mesh.Position = _robloxMeshOffset;
		}
		if (_robloxMeshVisual != null && GodotObject.IsInstanceValid(_robloxMeshVisual))
			_robloxMeshVisual.Scale = RobloxAssetResolver.SpecialMeshVisualScale(NodeSize, _robloxMeshScale, _robloxMeshUsesAsset, _robloxMeshType);
		Vector3 collisionScale = horizontalCylinder ? new Vector3(NodeSize.Y, NodeSize.X, NodeSize.Z) : NodeSize;
		Basis collisionBasis = horizontalCylinder ? new Basis(Vector3.Back, rotation.Z) : Basis.Identity;
		_primitiveCollisionPose = new Transform3D(collisionBasis, Vector3.Zero);
		if (_collider == null || !syncColliders) return collisionScale;

		if (_shape != ShapeEnum.Truss)
		{
			Shape3D[] scaledShapes = LoadScaledPrimitiveCollisionShapes(collisionScale);
			bool shapeChanged = _collider.Shape != scaledShapes[0];
			ApplyPrimaryColliderShape(scaledShapes[0]);
			if (shapeChanged) PostCollisionShapeUpdate(_collider);
			if (_primitiveColliders is { } resizedColliders)
				for (int index = 0; index < resizedColliders.Count && index + 1 < scaledShapes.Length; index++)
				{
					CollisionShape3D collision = resizedColliders[index];
					if (collision.Shape == scaledShapes[index + 1]) continue;
					collision.Shape = scaledShapes[index + 1];
					PostCollisionShapeUpdate(collision);
				}
		}
		else SyncOwnedCollisionShape(_collider);
		if (_primitiveColliders is { } colliders)
			foreach (CollisionShape3D collision in colliders) SyncOwnedCollisionShape(collision);
        // Remote shape links follow the primitive's rotation-only local pose.
        if (_primitiveCollisionLink != null) _primitiveCollisionLink.Transform = _primitiveCollisionPose;
		return collisionScale;
	}

	private Shape3D[] LoadScaledPrimitiveCollisionShapes(Vector3 scale)
	{
		string name = _shape.ToString();
		Shape3D fallback = Globals.LoadShape(name).Item2;
		if (_shape == ShapeEnum.Cylinder)
			fallback = LocalCollisionShapeBinding.UnitCylinderOrHull(fallback, scale);
		Shape3D[] sourceShapes = PrimitiveShapeCollision.Load(name, fallback);
		Shape3D[] scaledShapes = new Shape3D[sourceShapes.Length];
		for (int index = 0; index < sourceShapes.Length; index++)
			scaledShapes[index] = PrimitiveShapeCollision.Scale(sourceShapes[index], scale);
		return scaledShapes;
	}

	internal Node3D? GetPrimitiveCollisionLinkTarget(CollisionShape3D shape)
	{
		if (shape != _collider || _shape == ShapeEnum.Truss) return null;
		if (_primitiveCollisionLink == null)
		{
			_primitiveCollisionLink = new Node3D { Transform = _primitiveCollisionPose };
			GDNode3D.AddChild(_primitiveCollisionLink, false, Node.InternalMode.Back);
		}
		return _primitiveCollisionLink;
	}

	private void ApplyPrimaryColliderShape(Shape3D shape)
	{
		// Switch between a round cylinder and its convex elliptical fallback
		// before syncing the collider node's rotation-only local pose.
		if (_collider.Shape is CylinderShape3D && shape is not CylinderShape3D)
			_collider.Shape = shape;
		SyncOwnedCollisionShape(_collider);
		if (_collider.Shape != shape) _collider.Shape = shape;
	}

	internal bool SyncOwnedCollisionShape(CollisionShape3D shape)
	{
		// Explicit members keep their own pose when attached to a welded body.
		// Primitive dimensions live in the shared shape resource, not this pose.
		if (_shape == ShapeEnum.Truss && GetRemoteLinkLocalPose(shape) is { } localPose)
			return VehicleWeldAssembly.SyncShape(this, shape, localPose) ||
				LocalCollisionShapeBinding.Sync(GDNode3D, shape, localPose);
		if (_collider == null) return false;
		if (VehicleWeldAssembly.SyncShape(this, shape, _primitiveCollisionPose)) return true;
		return (shape == _collider || _primitiveColliders?.Contains(shape) == true) &&
			LocalCollisionShapeBinding.Sync(GDNode3D, shape, _primitiveCollisionPose);
	}

	private bool IsRobloxPartCylinderAlongX(RobloxMeshModifier? departingModifier = null) =>
		_shape == ShapeEnum.Cylinder && !string.IsNullOrEmpty(RobloxSourceClass) &&
		!Children.Any(child => child != departingModifier && child is RobloxMeshModifier &&
			string.Equals(child.RobloxSourceClass, "CylinderMesh", System.StringComparison.OrdinalIgnoreCase));

	private bool _robloxMeshUsesAsset;
	private bool _hasRobloxMeshDescriptor;
	private Vector3 _robloxMeshScale = Vector3.One;
	private Vector3 _robloxMeshOffset;
	internal bool HasBuiltinHeadVisual => _hasRobloxMeshDescriptor && _robloxMeshType == 0 && !_robloxMeshUsesAsset;
	internal Vector3 BuiltinHeadScale => RobloxAssetResolver.SpecialMeshVisualScale(NodeSize, _robloxMeshScale, false, 0);
	internal Vector3 BuiltinHeadOffset => _robloxMeshOffset;

	private void RefreshHeadDecals()
	{
		foreach (var child in Children)
			if (child is Decal decal) decal.RefreshMeshProjection();
	}

	internal void ApplyRobloxMeshModifier(Vector3 scale, Vector3 offset)
	{
		_robloxMeshScale = scale;
		_robloxMeshOffset = offset;
		UpdateMeshSize();
		if (_robloxMeshVisual != null && GodotObject.IsInstanceValid(_robloxMeshVisual))
		{
			_robloxMeshVisual.Scale = RobloxAssetResolver.SpecialMeshVisualScale(NodeSize, scale, _robloxMeshUsesAsset, _robloxMeshType);
			_robloxMeshVisual.Position = offset;
		}
		RefreshHeadDecals();
	}

	internal void ApplyRobloxMeshAssets(string meshId, string textureId, Vector3 vertexColor, int meshType)
	{
		_robloxMeshId = meshId ?? "";
		_robloxTextureId = textureId ?? "";
		_robloxVertexColor = vertexColor;
		_robloxMeshType = meshType;
		_hasRobloxMeshDescriptor = true;
		OverrideNoMultiMesh = true;
		if (!_isSeparateMesh && GDNode3D != null && GDNode3D.IsInsideTree())
		{
			// A Part may already be represented by a client MultiMesh when the
			// child SpecialMesh arrives. Remove that batched primitive before
			// adding an individually rendered Roblox mesh overlay.
			Root?.Bridge?.RemovePart(this);
			if (!_isSeparateMesh) CreateSeparateMesh();
		}
		UpdateRobloxMeshVisual();
		RefreshHeadDecals();
	}

	private void UpdateRobloxMeshVisual()
	{
		if (_mesh == null || !GodotObject.IsInstanceValid(_mesh)) return;
		long? meshId = RobloxNodeAdapter.ExtractAssetId(_robloxMeshId);
		if (!meshId.HasValue && long.TryParse(_robloxMeshId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long numericId))
			meshId = numericId;
		PackedScene? scene = meshId is > 0 ? RobloxAssetResolver.ResolveMesh(meshId.Value) : null;
		bool hasImportedAsset = meshId is > 0;
		Godot.Mesh? primitiveMesh = null;
		if (scene == null && !hasImportedAsset)
		{
			string? shapeName = _robloxMeshType switch
			{
				0 => "Head",
				3 => "Sphere",
				1 or 6 => "Brick",  // Torso is approximated with a block.
				2 => "Wedge",
				4 => "Cylinder",
				_ => null,
			};
			if (shapeName == "Head") primitiveMesh = RobloxPartFactory.CreateRobloxHeadMesh();
			else if (shapeName != null) primitiveMesh = Globals.LoadShape(shapeName).Item1;
		}
		if (scene == null && primitiveMesh == null)
		{
			if (_robloxMeshVisual != null && GodotObject.IsInstanceValid(_robloxMeshVisual)) _robloxMeshVisual.QueueFree();
			_robloxMeshVisual = null;
			_robloxMeshMaterials = null;
			_mesh.Visible = !IsHidden;
			if (hasImportedAsset)
			{
				string missing = meshId!.Value.ToString(CultureInfo.InvariantCulture);
				if (_lastMissingMeshId != missing)
				{
					GD.PushWarning($"Roblox mesh asset {missing} for '{RobloxSourcePath}' is absent from the hydrated bundle; keeping the Part visual and collision.");
					_lastMissingMeshId = missing;
				}
			}
			else if (_robloxMeshType is < 0 or > 6)
				GD.PushWarning($"Roblox SpecialMesh type {_robloxMeshType} for '{RobloxSourcePath}' has no local shape approximation; keeping the Part visual and collision.");
			return;
		}

		if (_robloxMeshVisual != null && GodotObject.IsInstanceValid(_robloxMeshVisual)) _robloxMeshVisual.QueueFree();
		_robloxMeshMaterials?.Clear();
		_robloxMeshVisual = scene != null ? RobloxAssetResolver.InstantiateMesh<Node3D>(scene) : new Node3D();
		if (scene == null && primitiveMesh != null)
			_robloxMeshVisual.AddChild(new MeshInstance3D { Mesh = primitiveMesh });
		_robloxMeshVisual.Name = "RobloxSpecialMeshVisual";
		_robloxMeshUsesAsset = scene != null;
		_robloxMeshVisual.Scale = RobloxAssetResolver.SpecialMeshVisualScale(NodeSize, _robloxMeshScale, _robloxMeshUsesAsset, _robloxMeshType);
		_robloxMeshVisual.Position = _robloxMeshOffset;
		GDNode3D.AddChild(_robloxMeshVisual);
		Texture2D? texture = null;
		long? textureId = RobloxNodeAdapter.ExtractAssetId(_robloxTextureId);
		if (!textureId.HasValue && long.TryParse(_robloxTextureId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedTextureId))
			textureId = parsedTextureId;
		if (textureId is > 0)
		{
			texture = RobloxAssetResolver.ResolveImage(textureId.Value);
			if (texture == null)
			{
				string missing = textureId.Value.ToString(CultureInfo.InvariantCulture);
				if (_lastMissingTextureId != missing)
				{
					GD.PushWarning($"Roblox texture asset {missing} for '{RobloxSourcePath}' is absent from the hydrated bundle; using the mesh's embedded material.");
					_lastMissingTextureId = missing;
				}
			}
		}
		else _lastMissingTextureId = "";
		foreach (Node child in Descendants(_robloxMeshVisual))
		{
			if (child is not MeshInstance3D { Mesh: { } geometry } meshInstance) continue;
			int surfaceCount = geometry.GetSurfaceCount();
			for (int surface = 0; surface < surfaceCount; surface++)
			{
				if (meshInstance.GetSurfaceOverrideMaterial(surface) != null) continue;
				Material? sourceMaterial = geometry.SurfaceGetMaterial(surface);
				StandardMaterial3D material = sourceMaterial is StandardMaterial3D standard
					? (StandardMaterial3D)standard.Duplicate()
					: new StandardMaterial3D();
				material.AlbedoColor = new Color(Color.R * _robloxVertexColor.X, Color.G * _robloxVertexColor.Y,
					Color.B * _robloxVertexColor.Z, Color.A);
				material.Transparency = Color.A < 1f
					? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled;
				if (texture != null) material.AlbedoTexture = texture;
				Material resolved=EffectiveMaterialVariant() is {} variant
					?variant.Definition((int)variant.AlphaMode.Value).CreateShader(RobloxMaterialService.Texture,1,material.AlbedoColor,material):material;
				meshInstance.SetSurfaceOverrideMaterial(surface, resolved);
				(_robloxMeshMaterials ??= []).Add(resolved);
			}
			meshInstance.CastShadow = _castShadows
				? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off;
		}
		_mesh.Visible = false;
		_robloxMeshVisual.Visible = !IsHidden;
		ApplyCanonicalR6DisplayMesh();
	}

	private static IEnumerable<Node> Descendants(Node root)
	{
		foreach (Node child in root.GetChildren())
		{
			yield return child;
			foreach (Node descendant in Descendants(child)) yield return descendant;
		}
	}

	public override void HiddenChanged(bool to)
	{
		if (_mesh != null && GodotObject.IsInstanceValid(_mesh)) _mesh.Visible = !to && _robloxMeshVisual == null;
		if (_robloxMeshVisual != null && GodotObject.IsInstanceValid(_robloxMeshVisual)) _robloxMeshVisual.Visible = !to;
		base.HiddenChanged(to);
	}

	public void RemoveSeparateMesh()
	{
		if (!_isSeparateMesh)
		{
			return;
		}
		_isSeparateMesh = false;
		if (Root != null && Root.Bridge != null)
		{
			Root.Bridge.SeparatedPartCount--;
		}
		_mesh?.Free();
		_mesh = null;
		_separateColorMaterial?.Dispose();
		_separateColorMaterial = null;
		_separateColorSource = null;
		_appliedSeparateColor = null;
		_trussMeshGeometry = null;
	}

	[Editable, ScriptProperty, DefaultValue(ShapeEnum.Brick)]
	public ShapeEnum Shape
	{
		get => _shape;
		set
		{
			if (_shape == value)
			{
				return;
			}

			_shape = value;
			UpdateRobloxMass();

			ShapeChanged?.Invoke();
			UpdateShape();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(PartMaterialEnum.SmoothPlastic)]
	public PartMaterialEnum Material
	{
		get => _material;
		set
		{
			if (_material == value)
			{
				return;
			}

			_material = value;
			if(!_assigningRobloxMaterial)RobloxMaterialName=CanonicalNativeMaterial(value);

			UpdateMaterial();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public override Color Color
	{
		get => _color;
		set
		{
			if (_color == value)
			{
				return;
			}

			_color = value;
			//GD.PushWarning("Set color: ", _color);

			UpdateColor();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(true)]
	public override bool CastShadows
	{
		get => _castShadows;
		set
		{
			if (_castShadows == value)
			{
				return;
			}

			_castShadows = value;

			UpdateShadow();
			OnPropertyChanged();
		}
	}

	// Override this to be excluded from MutliMesh
	internal bool OverrideNoMultiMesh = false;

	internal void UpdateShape(RobloxMeshModifier? departingModifier = null)
	{
		if (_collider == null) return;
		Vector3 collisionScale = UpdateMeshSize(departingModifier, syncColliders: false);
		if (_shape == ShapeEnum.Truss)
		{
			ClearPrimitiveColliders();
			UpdateTrussGeometry();
			return;
		}
		ClearTrussColliders();
		(Godot.Mesh mesh, _) = Globals.LoadShape(_shape.ToString());
		if (_isSeparateMesh)
		{
			_mesh?.Mesh = mesh;
		}
		Shape3D[] shapes = LoadScaledPrimitiveCollisionShapes(collisionScale);
		ApplyPrimaryColliderShape(shapes[0]);
		if (_primitiveCollisionLink != null) _primitiveCollisionLink.Transform = _primitiveCollisionPose;
		PostCollisionShapeUpdate(_collider);
		ClearPrimitiveColliders();
		for (int index = 1; index < shapes.Length; index++)
		{
			CollisionShape3D collision = new() { Shape = shapes[index] };
			GDNode3D.AddChild(collision, false, Node.InternalMode.Back);
			(_primitiveColliders ??= []).Add(collision);
			SyncOwnedCollisionShape(collision);
			AddCollisionShape(collision);
		}
		ApplyCanonicalR6DisplayMesh();
	}

	private void ClearPrimitiveColliders()
	{
		if (_primitiveColliders is not { } colliders) return;
		foreach (CollisionShape3D collision in colliders) RemoveCollisionShape(collision);
		colliders.Clear();
	}

	private void UpdateTrussGeometry(bool updateCollision = true)
	{
		var geometry = (Size: NodeSize.Abs(), Style: this is Truss truss ? NormalizeTrussStyle(truss.Style) : "alternatingsupports");
		var mesh = _isSeparateMesh && _trussMeshGeometry != geometry ? _mesh : null;
		bool rebuildCollision = updateCollision && _trussCollisionGeometry != geometry;
		if (mesh == null && !rebuildCollision) return;

		// Imported style aliases and repeated size updates can describe the same
		// truss. Replacing its unchanged shapes also rebuilds its touch mirrors.
		var components = BuildTrussComponents(geometry.Size, geometry.Style);
		if (mesh != null)
		{
			mesh.Mesh = BuildTrussMesh(components);
			_trussMeshGeometry = geometry;
		}
		if (rebuildCollision)
		{
			UpdateTrussCollisionShapes(components);
			_trussCollisionGeometry = geometry;
		}
	}

	private static Godot.Mesh BuildTrussMesh(List<(Vector3 Center, Vector3 Size, Basis Rotation)> components)
	{
		using SurfaceTool surface = new();
		surface.Begin(Godot.Mesh.PrimitiveType.Triangles);
		foreach (var member in components)
			AddTrussBox(surface, member.Center, member.Size, member.Rotation);
		return surface.Commit();
	}

	// Mesh and collision consume the same four-post, four-face framework.
	private static List<(Vector3 Center, Vector3 Size, Basis Rotation)> BuildTrussComponents(Vector3 size, string style)
	{
		size = new(Mathf.Max(.01f, size.X), Mathf.Max(.01f, size.Y), Mathf.Max(.01f, size.Z));
		float member = Mathf.Min(.25f, Mathf.Min(size.X, Mathf.Min(size.Y, size.Z)) * .125f);
		float xOffset = (size.X - member) * .5f, zOffset = (size.Z - member) * .5f;
		List<(Vector3 Center, Vector3 Size, Basis Rotation)> parts = [];
		void Box(Vector3 center, Vector3 dimensions) => parts.Add((center, dimensions, Basis.Identity));
		foreach (float x in new[] { -xOffset, xOffset })
		foreach (float z in new[] { -zOffset, zOffset })
			Box(new(x, 0, z), new(member, size.Y, member));

		// Divide the entire usable height, rather than leaving half bays at the ends.
		int bayCount = Mathf.Min(512, Mathf.Max(1, (int)Mathf.Ceil(size.Y / 2f)));
		float first = -size.Y * .5f + member * .5f;
		float usableHeight = size.Y - member;
		List<float> stations = [];
		for (int i = 0; i <= bayCount; i++)
			stations.Add(first + usableHeight * i / bayCount);
		foreach (float y in stations)
		{
			foreach (float z in new[] { -zOffset, zOffset })
				Box(new(0, y, z), new(size.X - member, member, member));
			foreach (float x in new[] { -xOffset, xOffset })
				Box(new(x, y, 0), new(member, member, size.Z - member));
		}

		if (style == "nosupports") return parts;
		void Diagonal(Vector3 center, Vector3 horizontal, float span, float rise)
		{
			Vector3 direction = horizontal * span + Vector3.Up * rise;
			Vector3 x = direction.Normalized(), z = x.Cross(Vector3.Up).Normalized();
			Basis rotation = new(x, z.Cross(x), z);
			parts.Add((center, new(direction.Length(), member, member), rotation));
		}
		for (int bay = 0; bay < stations.Count - 1; bay++)
		{
			float rise = (stations[bay + 1] - stations[bay]) * (bay % 2 == 0 ? 1f : -1f);
			float y = (stations[bay] + stations[bay + 1]) * .5f;
			foreach (float sign in new[] { -1f, 1f })
			{
				Diagonal(new(0, y, sign * zOffset), Vector3.Right, size.X - member, rise);
				Diagonal(new(sign * xOffset, y, 0), Vector3.Back, size.Z - member, rise);
				if (style == "bridgestylesupports")
				{
					Diagonal(new(0, y, sign * zOffset), Vector3.Right, size.X - member, -rise);
					Diagonal(new(sign * xOffset, y, 0), Vector3.Back, size.Z - member, -rise);
				}
			}
		}
		return parts;
	}

	private static string NormalizeTrussStyle(string style)
	{
		string value = (style ?? "").Trim();
		int separator = value.LastIndexOf('.');
		if (separator >= 0) value = value[(separator + 1)..];
		return value.ToLowerInvariant() switch
		{
			"2" or "nosupports" => "nosupports",
			"1" or "bridgestylesupports" or "bridge_style_supports" => "bridgestylesupports",
			_ => "alternatingsupports",
		};
	}

	private static void AddTrussBox(SurfaceTool surface, Vector3 center, Vector3 size, Basis rotation)
	{
		Vector3 h = size * 0.5f;
		Vector3 Point(float x, float y, float z)
		{
			return center + rotation * new Vector3(x, y, z);
		}
		void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal)
		{
			Vector3 RotateNormal(Vector3 n) => rotation * n;
			void Vertex(Vector3 p, Vector2 uv) { surface.SetNormal(RotateNormal(normal)); surface.SetUV(uv); surface.AddVertex(p); }
			Vertex(a, Vector2.Zero); Vertex(b, Vector2.Right); Vertex(c, Vector2.One);
			Vertex(a, Vector2.Zero); Vertex(c, Vector2.One); Vertex(d, Vector2.Up);
		}
		Quad(Point(-h.X, h.Y, -h.Z), Point(h.X, h.Y, -h.Z), Point(h.X, h.Y, h.Z), Point(-h.X, h.Y, h.Z), Vector3.Up);
		Quad(Point(-h.X, -h.Y, h.Z), Point(h.X, -h.Y, h.Z), Point(h.X, -h.Y, -h.Z), Point(-h.X, -h.Y, -h.Z), Vector3.Down);
		Quad(Point(-h.X, -h.Y, h.Z), Point(-h.X, h.Y, h.Z), Point(h.X, h.Y, h.Z), Point(h.X, -h.Y, h.Z), Vector3.Back);
		Quad(Point(h.X, -h.Y, -h.Z), Point(h.X, h.Y, -h.Z), Point(-h.X, h.Y, -h.Z), Point(-h.X, -h.Y, -h.Z), Vector3.Forward);
		Quad(Point(h.X, -h.Y, h.Z), Point(h.X, h.Y, h.Z), Point(h.X, h.Y, -h.Z), Point(h.X, -h.Y, -h.Z), Vector3.Right);
		Quad(Point(-h.X, -h.Y, -h.Z), Point(-h.X, h.Y, -h.Z), Point(-h.X, h.Y, h.Z), Point(-h.X, -h.Y, h.Z), Vector3.Left);
	}

	private void UpdateTrussCollisionShapes(List<(Vector3 Center, Vector3 Size, Basis Rotation)> components)
	{
		var boxesBySize = new Dictionary<Vector3, BoxShape3D>();
		for (int index = 0; index < components.Count; index++)
		{
			CollisionShape3D collision;
			if (index == 0) collision = _collider;
			else
			{
				int extraIndex = index - 1;
				var colliders = _trussColliders ??= [];
				while (colliders.Count <= extraIndex)
				{
					CollisionShape3D extra = new();
					GDNode3D.AddChild(extra, false, Node.InternalMode.Back);
					colliders.Add(extra);
				}
				collision = colliders[extraIndex];
			}
			(Vector3 center, Vector3 componentSize, Basis rotation) = components[index];
			// The dimensions are immutable after creation. Repeated members can
			// share a shape resource while retaining their own local transforms.
			if (!boxesBySize.TryGetValue(componentSize, out var box))
				boxesBySize.Add(componentSize, box = new BoxShape3D { Size = componentSize });
			collision.Shape = box;
			SetRemoteLinkLocalPose(collision, new Transform3D(rotation, center));
			if (!CollisionShapes.Contains(collision)) AddCollisionShape(collision);
			else PostCollisionShapeUpdate(collision);
		}
		if (_trussColliders is not { } remainingColliders) return;
		while (remainingColliders.Count > Math.Max(0, components.Count - 1))
		{
			CollisionShape3D extra = remainingColliders[^1];
			remainingColliders.RemoveAt(remainingColliders.Count - 1);
			RemoveCollisionShape(extra);
		}
	}

	private void ClearTrussColliders()
	{
		_trussMeshGeometry = null;
		_trussCollisionGeometry = null;
		if (_collider != null) SetRemoteLinkLocalPose(_collider, null);
		if (_trussColliders is not { } colliders) return;
		foreach (CollisionShape3D collision in colliders)
			RemoveCollisionShape(collision);
		colliders.Clear();
	}

	internal void UpdateMaterial()
	{
		if (!_isSeparateMesh || _mesh == null)
		{
			return;
		}

		_meshMaterial = Globals.LoadMaterial(_material, Color.A);
		_mesh.MaterialOverride = _meshMaterial;

		UpdateColor();
	}

	internal void UpdateColor()
	{
		if (_isSeparateMesh && _mesh != null)
		{
			Material targetMat = ResolveRobloxVariantMaterial()??Globals.LoadMaterial(_material, Color.A);
			// Polytoria #1478 removes per-instance shader uniforms. Keep this
			// fork's separate CSG/tool meshes, with one owned tint material per
			// part instead of mutating the shared MultiMesh material.
			if (targetMat is ShaderMaterial sourceShader && !HannabonTerrainMaterialShader.IsVariant(sourceShader))
			{
				if (!ReferenceEquals(_separateColorSource, targetMat) || _separateColorMaterial == null)
				{
					_separateColorMaterial?.Dispose();
					_separateColorSource = targetMat;
					_separateColorMaterial = (ShaderMaterial)targetMat.Duplicate();
					_appliedSeparateColor = null;
				}
				if (_appliedSeparateColor != _color)
				{
					_separateColorMaterial.SetShaderParameter("color", _color);
					_appliedSeparateColor = _color;
				}
				targetMat = _separateColorMaterial;
			}
			if (!ReferenceEquals(_meshMaterial, targetMat))
			{
				_meshMaterial = targetMat;
				_mesh.MaterialOverride = _meshMaterial;
			}

			if(_meshMaterial is ShaderMaterial shader&&HannabonTerrainMaterialShader.IsVariant(shader))HannabonTerrainMaterialShader.SetColor(shader,_color);
			else if(_meshMaterial is StandardMaterial3D standard)standard.AlbedoColor=_color;
		}
		if (_robloxMeshMaterials is { } materials)
		{
			foreach (Material material in materials)
			{
				var meshColor=new Color(_color.R*_robloxVertexColor.X,_color.G*_robloxVertexColor.Y,_color.B*_robloxVertexColor.Z,_color.A);
				if(material is ShaderMaterial shader)HannabonTerrainMaterialShader.SetColor(shader,meshColor);
				else if(material is StandardMaterial3D standard)standard.AlbedoColor=meshColor;
			}
		}

		UpdateCamLayer();
	}

	internal void UpdateShadow()
	{
		if (_isSeparateMesh)
		{
			_mesh?.CastShadow = _castShadows ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off;
		}
	}

	private Aabb PointsToBound(Vector3[] points, Basis transform)
	{
		Aabb bound = new(Vector3.Zero, Vector3.Zero);

		foreach (Vector3 point in points)
		{
			bound = bound.Expand(transform * point);
		}

		return bound;
	}

	public override Aabb GetSelfBound()
	{
		Transform3D t = GetGlobalTransform();

		Vector3 localSize = Size;
		Vector3 he = localSize / 2f;

		// get pure rotation matrix
		Basis rot = t.Basis.Orthonormalized();

		Vector3 center = t.Origin;

		Aabb bound;
		switch (Shape)
		{
			case ShapeEnum.Wedge:
				bound = PointsToBound([
					new( 1,-1, 1 ),
					new(-1, 1, 1 ),
					new(-1,-1, 1 ),
					new( 1,-1,-1 ),
					new(-1, 1,-1 ),
					new(-1,-1,-1 ),
				], rot.ScaledLocalCompat(he));
				bound.Position += center;
				return bound;
			case ShapeEnum.Corner:
				bound = PointsToBound([
					new( 1,-1, 1 ),
					new(-1,-1, 1 ),
					new( 1,-1,-1 ),
					new(-1,-1,-1 ),
					new(-1, 1,-1 ),
				], rot.ScaledLocalCompat(he));
				bound.Position += center;
				return bound;
			case ShapeEnum.Concave:
				bound = PointsToBound([
					new( 1,-1,-1 ),
					new( 1, 1, 1 ),
					new( 1,-1, 1 ),
					new(-1,-1,-1 ),
					new(-1, 1, 1 ),
					new(-1,-1, 1 ),
				], rot.ScaledLocalCompat(he));
				bound.Position += center;
				return bound;
			case ShapeEnum.ConcaveCorner:
				bound = PointsToBound([
					new( 1,-1,-1 ),
					new( 1,-1, 1 ),
					new(-1,-1,-1 ),
					new(-1, 1, 1 ),
					new(-1,-1, 1 ),
				], rot.ScaledLocalCompat(he));
				bound.Position += center;
				return bound;
			case ShapeEnum.TriangleCorner:
			case ShapeEnum.TriangleConcaveCorner:
				bound = PointsToBound([
					new( 1,-1, 1 ),
					new(-1,-1,-1 ),
					new(-1, 1, 1 ),
					new(-1,-1, 1 ),
				], rot.ScaledLocalCompat(he));
				bound.Position += center;
				return bound;
			case ShapeEnum.Brick:
			case ShapeEnum.Truss:
			case ShapeEnum.Frame:
			default: // Sphere Cylinder Cone Bevel Octant Torus BeveledCorner are currently unimplemented
				Vector3 worldExtents = rot.X.Abs() * he.X + rot.Y.Abs() * he.Y + rot.Z.Abs() * he.Z;
				return new(center - worldExtents, worldExtents * 2);
		}
	}

	[ScriptEnum("PartShape")]
	public enum ShapeEnum
	{
		Brick = 0,
		Sphere = 1,
		Cylinder = 2,
		Cone = 3,
		Wedge = 4,
		Corner = 5,
		Bevel = 6,
		Concave = 7,
		Truss = 8,
		Frame = 9,
		Octant = 10,
		Torus = 11,
		BeveledCorner = 12,
		ConcaveCorner = 13,
		TriangleCorner = 14,
		TriangleConcaveCorner = 15
	}

	[Attributes.Obsolete("This should not be used, it's here only for compatibility with legacy scripts.")]
	public enum LegacyShapeEnum
	{
		Brick = 0,
		Ball = 1,
		Cylinder = 2,
		Wedge = 4,
		Truss = 8,
		TrussFrame = 9,
		Bevel = 6,
		QuarterPipe = 7,
		Cone = 3,
		CornerWedge = 5,
	}

	[ScriptEnum]
	[CreatorEnumOptions(SortOption = EnumSortOption.Alphabetical)]
	public enum PartMaterialEnum
	{
		SmoothPlastic,
		Brick,
		Concrete,
		Dirt,
		Fabric,
		Grass,
		Ice,
		Marble,
		Metal,
		MetalGrid,
		MetalPlate,
		Neon,
		Planks,
		Plastic,
		Plywood,
		RustyIron,
		Sand,
		Sandstone,
		Snow,
		Stone,
		Wood
	}
}
