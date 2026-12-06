// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Resources;
using Polytoria.Enums;
using Polytoria.Scripting;
using Polytoria.Utils;
using Polytoria.Compatibility.Roblox;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class Mesh : Entity
{
	private MeshAsset? _asset;
	private Action<Resource>? _meshAssetLoadedHandler;
	private Action? _meshAssetDeletedHandler;
	private int _meshAssetGeneration;

	private int _assetID = 0;
	private bool _includeOffset;

	private Node3D _meshContainer = null!; // scaled
	private Node3D? _meshNode = null; // offset only

	private CollisionTypeEnum _collisionType = CollisionTypeEnum.Bounds;
	private TextureFilterEnum _textureFilter;
	private bool _playAnimationOnStart;
	private bool _usePartColor;
	private Color _color = new(1, 1, 1);
	private bool _castShadows;
	private AnimationPlayer? _animPlay;
	private readonly List<MeshInstance3D> _meshInstances = [];
	private readonly List<Material> _materials = [];
	private List<BaseMaterial3D>? _robloxMeshOverrideMaterials;
	private bool _robloxDoubleSided;
	private static readonly ConditionalWeakTable<ArrayMesh, ImportedCollisionShapes> ImportedCollisionByGeometry = new();
	private Resource? _prevResource;
	private string _robloxMeshId = "";
	private string _robloxTextureId = "";
	private string _robloxCsgKey = "";
	private RobloxImageAsset? _robloxTextureAsset;
	private Action<Resource>? _robloxTextureLoadedHandler;
	private Action? _robloxTextureDeletedHandler;
	private int _robloxTextureGeneration;
	private Texture2D? _robloxTexture;
	private Vector3 _robloxVertexColor = Vector3.One;
	private string _robloxRenderFidelity = "Automatic";
	private int _robloxPartShape;

	[Editable, ScriptLegacyProperty("DoubleSided"), SyncVar(ServerOnly = true)]
	public bool RobloxDoubleSided
	{
		get => _robloxDoubleSided;
		set
		{
			if (_robloxDoubleSided == value) return;
			_robloxDoubleSided = value;
			ApplyRobloxMeshCulling();
			if (RobloxSourceClass == "MeshPart") RefreshMeshMaterialVariant();
			OnPropertyChanged();
		}
	}

	private void ApplyRobloxMeshCulling()
	{
		if (RobloxSourceClass != "MeshPart") return;
		var cullMode = _robloxDoubleSided ? BaseMaterial3D.CullModeEnum.Disabled : BaseMaterial3D.CullModeEnum.Back;
		foreach (Material material in _materials)
			if (material is BaseMaterial3D surface) surface.CullMode = cullMode;
		if (_robloxMeshOverrideMaterials != null)
			foreach (BaseMaterial3D material in _robloxMeshOverrideMaterials) material.CullMode = cullMode;
	}

	// A Roblox Part carrying a folded BlockMesh/CylinderMesh may materialize as
	// Mesh without an external MeshId. Keep its primitive visible and collidable.
	[Editable, ScriptLegacyProperty("Shape")]
	public int Shape
	{
		get => _robloxPartShape;
		set
		{
			_robloxPartShape = value;
			// Property-copy order applies RobloxCollisionData/CSG descriptors
			// before Shape. Do not replace a creator-supplied surface with the
			// folded BlockMesh primitive while cloning/importing a UnionOperation.
			if (Asset == null && string.IsNullOrEmpty(_robloxCollisionData)
				&& string.IsNullOrEmpty(_robloxCsgKey) && string.IsNullOrEmpty(RobloxGeometryReferent))
				CreateRobloxPrimitive();
			OnPropertyChanged();
		}
	}

	private void CreateRobloxPrimitive()
	{
		if (_meshContainer == null) return;
		MeshInstance3D primitive = new()
		{
			Name = "RobloxPrimitive",
			Mesh = _robloxPartShape == 2 ? new CylinderMesh { TopRadius = 0.5f, BottomRadius = 0.5f, Height = 1f }
				: new BoxMesh { Size = Vector3.One },
		};
		PackedScene scene = new();
		scene.Pack(primitive);
		primitive.Free();
		OnResourceLoaded(scene);
	}

	[Editable]
	public string RobloxRenderFidelity
	{
		get => _robloxRenderFidelity;
		set { _robloxRenderFidelity = value ?? "Automatic"; OnPropertyChanged(); }
	}

	[Editable, ScriptLegacyProperty("MeshId")]
	public string RobloxMeshId
	{
		get => _robloxMeshId;
		set
		{
			_robloxMeshId = value ?? "";
			long? id = RobloxNodeAdapter.ExtractAssetId(_robloxMeshId);
			if (!id.HasValue && long.TryParse(_robloxMeshId, out long numeric)) id = numeric;
			if (id is > 0)
			{
				RobloxMeshAsset asset = New<RobloxMeshAsset>();
				asset.RobloxAssetID = id.Value;
				Asset = asset;
			}
			else Asset = null;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptLegacyProperty("TextureID")]
	public string RobloxTextureId
	{
		get => _robloxTextureId;
		set
		{
			_robloxTextureId = value ?? "";
			long? id = RobloxNodeAdapter.ExtractAssetId(_robloxTextureId);
			if (!id.HasValue && long.TryParse(_robloxTextureId, out long numeric)) id = numeric;
			SetRobloxTexture(id is > 0 ? id : null);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptLegacyProperty("TextureId")]
	public string RobloxTextureIdAlias { get => RobloxTextureId; set => RobloxTextureId = value; }

	[Editable]
	public string RobloxCsgKey
	{
		get => _robloxCsgKey;
		set
		{
			_robloxCsgKey = value ?? "";
			PackedScene? scene = RobloxAssetResolver.ResolveCsg(_robloxCsgKey);
			if (scene != null)
			{
				RobloxMeshAsset asset = New<RobloxMeshAsset>();
				asset.SetResolvedScene(scene);
				Asset = asset;
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public override bool Anchored
	{
		get => base.Anchored;
		set
		{
			bool changed = base.Anchored != value;
			base.Anchored = value;
			// RobloxCollisionData is copied before inherited Physical.Anchored.
			// Rebuild after the final anchoring state so static open CSG surfaces
			// use triangle collision instead of a degenerate convex hull.
			if (changed && _robloxCollisionData.Length > 0) RecalculateCollision();
		}
	}

	internal Vector3 RobloxVertexColor
	{
		get => _robloxVertexColor;
		set { _robloxVertexColor = value; UpdateColor(); }
	}

	[Editable, ScriptProperty]
	public MeshAsset? Asset
	{
		get => _asset;
		set
		{
			if (ReferenceEquals(_asset, value)) return;
			int generation = unchecked(++_meshAssetGeneration);
			DetachAsset();
			_asset = value;
			if (_meshNode != null && Node.IsInstanceValid(_meshNode))
			{
				_meshNode.QueueFree();
			}
			ClearCollisionShapes();
			_meshNode = null;
			_prevResource = null;
			_meshAssetLoadedHandler = null;
			_meshAssetDeletedHandler = null;
			if (value != null && IsCurrentMeshAssetBinding(value, generation))
			{
				Loading = true;
				value.LinkTo(this);
				_meshAssetLoadedHandler = resource => OnResourceLoaded(value, generation, resource);
				_meshAssetDeletedHandler = () => OnMeshAssetDeleted(value, generation);
				value.ResourceLoaded += _meshAssetLoadedHandler;
				value.Deleted += _meshAssetDeletedHandler;
				if (value.IsResourceLoaded && value.Resource != null)
				{
					OnResourceLoaded(value, generation, value.Resource);
				}
				else
				{
					value.QueueLoadResource();
				}
			}
			if (value != null && IsCurrentMeshAssetBinding(value, generation)) value.PropertyChanged.Connect(UpdateColor);
			OnPropertyChanged();
		}
	}

	private void DetachAsset()
	{
		if (_asset == null) return;
		if (_meshAssetLoadedHandler != null) _asset.ResourceLoaded -= _meshAssetLoadedHandler;
		if (_meshAssetDeletedHandler != null) _asset.Deleted -= _meshAssetDeletedHandler;
		_asset.PropertyChanged.Disconnect(UpdateColor);
		_asset.UnlinkFrom(this);
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Use Asset instead"), CloneIgnore]
	public int AssetID
	{
		get => _assetID;
		set
		{
			_assetID = value;
			CreatePTMeshAsset();
			if (_asset != null)
			{
				if (_asset.IsResourceLoaded && _asset.Resource != null)
				{
					OnResourceLoaded(_asset.Resource);
				}
				else
				{
					_asset.QueueLoadResource();
				}
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool IncludeOffset
	{
		get => _includeOffset;
		set
		{
			_includeOffset = value;
			UpdateMeshOffset();
		}
	}

	[Editable, ScriptProperty]
	public CollisionTypeEnum CollisionType
	{
		get => _collisionType;
		set
		{
			_collisionType = value;
			RecalculateCollision();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(TextureFilterEnum.Linear)]
	public TextureFilterEnum TextureFilter
	{
		get => _textureFilter;
		set
		{
			_textureFilter = value;
			UpdateTextureFilter();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool PlayAnimationOnStart
	{
		get => _playAnimationOnStart;
		set
		{
			_playAnimationOnStart = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool UsePartColor
	{
		get => _usePartColor;
		set
		{
			_usePartColor = value;
			UpdateColor();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public override Color Color
	{
		get => _color;
		set
		{
			_color = value;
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
			_castShadows = value;
			UpdateShadows();
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public string? CurrentAnimation
	{
		get
		{
			if (_animPlay != null)
			{
				return _animPlay.CurrentAnimation;
			}
			return null;
		}
	}

	[ScriptProperty]
	public bool IsAnimationPlaying
	{
		get
		{
			if (_animPlay != null)
			{
				return _animPlay.IsPlaying();
			}
			return false;
		}
	}

	[ScriptProperty] public bool Loading { get; private set; } = false;

	[ScriptProperty] public PTSignal Loaded { get; private set; } = new();

	[ScriptEnum("MeshCollisionType")]
	public enum CollisionTypeEnum
	{
		Bounds,
		Convex,
		Exact
	}

	public override void Init()
	{
		_meshContainer = new Node3D();
		GDNode3D.AddChild(_meshContainer);

		base.Init();
	}

	public override void InitOverrides()
	{
		Size = Vector3.One * 0.5f;
		base.InitOverrides();
	}

	public override void PreDelete()
	{
		DetachAsset();
		_asset = null;
		_variantOriginalMaterials.Clear();
		unchecked { _robloxTextureGeneration++; }
		if (_robloxTextureAsset != null)
		{
			if (_robloxTextureLoadedHandler != null) _robloxTextureAsset.ResourceLoaded -= _robloxTextureLoadedHandler;
			if (_robloxTextureDeletedHandler != null) _robloxTextureAsset.Deleted -= _robloxTextureDeletedHandler;
			_robloxTextureAsset.UnlinkFrom(this);
		}
		_robloxTextureAsset = null;
		_robloxTextureLoadedHandler = null;
		_robloxTextureDeletedHandler = null;
		_materials.Clear();
		_robloxMeshOverrideMaterials?.Clear();
		_meshInstances.Clear();
		base.PreDelete();
	}

	private void CreatePTMeshAsset()
	{
		Asset = New<PTMeshAsset>();
		if (Asset is PTMeshAsset mesh)
		{
			mesh.AssetID = (uint)_assetID;
		}
	}

	private static BaseMaterial3D.TextureFilterEnum ToGodotTextureFilter(TextureFilterEnum filter)
	{
		return filter switch
		{
			TextureFilterEnum.Nearest => BaseMaterial3D.TextureFilterEnum.NearestWithMipmaps,
			TextureFilterEnum.NearestNoMipmaps => BaseMaterial3D.TextureFilterEnum.Nearest,
			TextureFilterEnum.Linear => BaseMaterial3D.TextureFilterEnum.LinearWithMipmaps,
			TextureFilterEnum.LinearNoMipmaps => BaseMaterial3D.TextureFilterEnum.Linear,
			_ => BaseMaterial3D.TextureFilterEnum.Linear,
		};
	}

	private void UpdateTextureFilter()
	{
		BaseMaterial3D.TextureFilterEnum godotFilter = ToGodotTextureFilter(_textureFilter);

		foreach (Material material in _materials)
		{
			if (material is BaseMaterial3D baseMaterial)
			{
				baseMaterial.TextureFilter = godotFilter;
			}
		}
	}

	private void OnResourceLoaded(Resource resource)
	{
		if (_prevResource == resource) return;
		_prevResource = resource;

		if (resource is PackedScene scene)
		{
			if (!Node.IsInstanceValid(GDNode)) return;
			_animPlay = null;
			if (_meshNode != null && Node.IsInstanceValid(_meshNode))
			{
				_meshNode?.QueueFree();
				_meshNode = null;
			}

			Node3D obj = scene.Instantiate<Node3D>();
			_meshNode = obj;
			_meshNode.Visible = false;
			_animPlay = _meshNode.GetNodeOrNull<AnimationPlayer>("AnimationPlayer");

			_meshInstances.Clear();
			_materials.Clear();
			_robloxMeshOverrideMaterials?.Clear();

			// Animation tracks can address resources through the mesh property.
			// Static scene instances can keep the mesh shared.
			bool shareGeometry = _animPlay == null;
			bool applyRobloxCulling = RobloxSourceClass == "MeshPart";
			foreach (MeshInstance3D m3d in GetMeshInstances(_meshNode))
			{
				if (m3d.Mesh is not { } geometry) continue;
				_meshInstances.Add(m3d);
				if (applyRobloxCulling && m3d.MaterialOverride is BaseMaterial3D nodeMaterial)
				{
					var localMaterial = (BaseMaterial3D)nodeMaterial.Duplicate();
					m3d.MaterialOverride = localMaterial;
					(_robloxMeshOverrideMaterials ??= []).Add(localMaterial);
				}
				if (!shareGeometry)
				{
					geometry = (Godot.Mesh)geometry.Duplicate();
					m3d.Mesh = geometry;
				}
				int surfaceCount = geometry.GetSurfaceCount();
				for (int i = 0; i < surfaceCount; i++)
				{
					// Keep the instance's color and texture on its own material.
					if (m3d.GetSurfaceOverrideMaterial(i) is { } surfaceOverride)
					{
						if (applyRobloxCulling && surfaceOverride is BaseMaterial3D standardOverride)
						{
							var localMaterial = (BaseMaterial3D)standardOverride.Duplicate();
							m3d.SetSurfaceOverrideMaterial(i, localMaterial);
							(_robloxMeshOverrideMaterials ??= []).Add(localMaterial);
						}
						if (shareGeometry) continue;
					}
					Material? sourceMaterial = geometry.SurfaceGetMaterial(i);
					Material mat = sourceMaterial == null
						? new StandardMaterial3D()
						: (Material)sourceMaterial.Duplicate();
					if (shareGeometry) m3d.SetSurfaceOverrideMaterial(i, mat);
					else geometry.SurfaceSetMaterial(i, mat);
					_materials.Add(mat);
					if (mat is StandardMaterial3D sm3d)
					{
						mat.SetMeta("_origin_clr", sm3d.AlbedoColor);
						mat.SetMeta("_origin_hasalpha", sm3d.Transparency != BaseMaterial3D.TransparencyEnum.Disabled);
						mat.SetMeta("_origin_texture", sm3d.AlbedoTexture);
					}
				}
			}

			ApplyRobloxMeshCulling();
			UpdateColor();
			ApplyRobloxTexture();
			UpdateShadows();
			UpdateTextureFilter();

			_meshContainer.AddChild(obj);
			if (applyRobloxCulling && obj.IsInsideTree()) RefreshMeshMaterialVariant();

			if (PlayAnimationOnStart && _animPlay != null)
			{
				string[] animList = _animPlay.GetAnimationList();
				if (animList.Length > 0)
				{
					PlayAnimation(animList[0]);
				}
			}

			UpdateMeshOffset();

			Loading = false;
			Loaded.Invoke();
		}
	}

	private bool IsCurrentMeshAssetBinding(MeshAsset asset, int generation)
		=> !IsDeleted && !asset.IsDeleted && generation == _meshAssetGeneration && ReferenceEquals(_asset, asset);

	private void OnMeshAssetDeleted(MeshAsset asset, int generation)
	{
		if (!IsDeleted && generation == _meshAssetGeneration && ReferenceEquals(_asset, asset)) Asset = null;
	}

	private void OnResourceLoaded(MeshAsset asset, int generation, Resource resource)
	{
		if (!IsCurrentMeshAssetBinding(asset, generation)) return;
		OnResourceLoaded(resource);
	}

	public override void HiddenChanged(bool to)
	{
		_meshNode?.Visible = !to;
		base.HiddenChanged(to);
	}

	[ScriptMethod]
	public void PlayAnimation(string animationName, float speed = 1.0f, bool loop = true)
	{
		if (_animPlay == null) { return; }
		Godot.Animation targetAnim = _animPlay.GetAnimation(animationName);
		if (targetAnim != null)
		{
			targetAnim.LoopMode = loop ? Godot.Animation.LoopModeEnum.Linear : Godot.Animation.LoopModeEnum.None;
			_animPlay.Play(animationName, -1, speed);
		}
	}

	[ScriptLegacyMethod("PlayAnimation")]
	public void LegacyPlayAnimation(string animationName, string _ = "", float speed = 1.0f, bool loop = true)
	{
		PlayAnimation(animationName, speed, loop);
	}

	[ScriptMethod]
	public void StopAnimation(string? animationName = null)
	{
		if (_animPlay == null) { return; }
		if (animationName != null)
		{
			if (_animPlay.CurrentAnimation == animationName)
			{
				_animPlay.Stop(true);
			}
		}
		else
		{
			_animPlay.Stop(true);
		}
	}

	[ScriptMethod]
	public string[] GetAnimations()
	{
		if (_animPlay == null) { return []; }
		return _animPlay.GetAnimationList();
	}

	[ScriptMethod]
	public MeshAnimationInfo[] GetAnimationInfo()
	{
		if (_animPlay == null) { return []; }
		List<MeshAnimationInfo> animInfo = [];

		foreach (string animKey in _animPlay.GetAnimationList())
		{
			Godot.Animation anim = _animPlay.GetAnimation(animKey);
			animInfo.Add(new()
			{
				Name = animKey,
				Length = anim.Length,
				IsPlaying = _animPlay.CurrentAnimation == animKey
			});
		}

		return [.. animInfo];
	}

	private void UpdateColor()
	{
		foreach (Material item in _materials)
		{
			if (item is StandardMaterial3D sm)
			{
				// Setting null metadata removes the key in Godot. Untextured
				// imported meshes are valid and must not log an error per recolor.
				Texture2D? originalTexture = sm.HasMeta("_origin_texture") ? sm.GetMeta("_origin_texture").As<Texture2D>() : null;
				Color origin = sm.GetMeta("_origin_clr").AsColor();
				bool hasAlpha = sm.GetMeta("_origin_hasalpha").AsBool();
				Color setto = new(_color.R * _robloxVertexColor.X, _color.G * _robloxVertexColor.Y,
					_color.B * _robloxVertexColor.Z, _color.A);


				if (Asset is PTMeshAsset ptma && ptma.Texture?.Resource is Texture2D t2d)
				{
					sm.AlbedoTexture = t2d;
				}
				else
				{
					sm.AlbedoTexture = originalTexture;
				}

				if (!UsePartColor)
				{
					// Retain imported RGB without discarding the instance opacity.
					// Texture and vertex alpha are still applied by the material.
					setto = new(origin.R * _robloxVertexColor.X, origin.G * _robloxVertexColor.Y,
						origin.B * _robloxVertexColor.Z, origin.A * _color.A);
				}
				sm.AlbedoColor = setto;
				if (!hasAlpha)
					sm.Transparency = setto.A < 1 ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled;
			}
		}

		UpdateCamLayer();
		RefreshMeshMaterialVariant();
	}

	private void UpdateShadows()
	{
		foreach (MeshInstance3D item in _meshInstances)
		{
			item.CastShadow = _castShadows ? GeometryInstance3D.ShadowCastingSetting.On : GeometryInstance3D.ShadowCastingSetting.Off;
		}
	}

	private void UpdateMeshOffset()
	{
		if (_meshNode == null)
		{
			return;
		}
		if (IncludeOffset)
		{
			_meshNode.Position = Vector3.Zero;
		}
		else
		{
			_meshNode.ForceUpdateTransform();
			Vector3 offset = -_meshNode.CalculateBounds().GetCenter();

			_meshNode.Position = offset;
		}
		_meshNode.Visible = !IsHidden;

		RecalculateCollision();
	}

	private void RecalculateCollision()
	{
		if (_meshNode == null)
		{
			return;
		}
		// Clear old collisions
		ClearCollisionShapes();

		if (CollisionType == CollisionTypeEnum.Bounds)
		{
			// Create box collision from AABB
			foreach (MeshInstance3D meshInstance in GetMeshInstances(_meshNode))
			{
				Aabb bounds = meshInstance.GetAabb();
				BoxShape3D boxShape = new()
				{
					Size = bounds.Size
				};
				CollisionShape3D collisionShape = new()
				{
					Shape = boxShape,
				};
				GDNode3D.AddChild(collisionShape);

				SetRemoteLinkTarget(collisionShape, meshInstance);
				SetRemoteLinkOffset(collisionShape, bounds.GetCenter());
				AddCollisionShape(collisionShape);
			}
		}
		else if (CollisionType == CollisionTypeEnum.Convex || CollisionType == CollisionTypeEnum.Exact)
		{
			// The included static CSG surfaces can contain open triangles
			// (terrain grass). Preserve those as triangles, not invalid hulls.
			bool convex = CollisionType == CollisionTypeEnum.Convex && !(Anchored && _robloxCollisionData.Length > 0);
			foreach (MeshInstance3D meshInstance in GetMeshInstances(_meshNode))
			{
				Godot.Mesh mesh = meshInstance.Mesh;
				Shape3D shape = _animPlay == null && mesh is ArrayMesh imported
					? ImportedCollisionByGeometry.GetValue(imported, static geometry => new(geometry)).Get(imported, convex)
					: CreateMeshCollisionShape(mesh, convex);

				CollisionShape3D collisionShape = new()
				{
					Shape = shape,
					DebugColor = Color.FromString("#F2821B", new Color())
				};

				GDNode3D.AddChild(collisionShape);
				SetRemoteLinkTarget(collisionShape, meshInstance);
				AddCollisionShape(collisionShape);
			}
		}

		UpdateCollision();
	}

	private sealed class ImportedCollisionShapes
	{
		private ulong _convex, _concave;
		public ImportedCollisionShapes(ArrayMesh mesh) => mesh.Changed += Invalidate;
		private void Invalidate() => _convex = _concave = 0;
		public Shape3D Get(ArrayMesh mesh, bool convex)
		{
			// The collision nodes own the shape. The cache must not retain
			// an unused hull simply because the visual asset stays loaded.
			ref ulong id = ref (convex ? ref _convex : ref _concave);
			if (id != 0 && GodotObject.InstanceFromId(id) is Shape3D existing) return existing;
			Shape3D shape = CreateMeshCollisionShape(mesh, convex);
			id = shape.GetInstanceId();
			return shape;
		}
	}

	private static Shape3D CreateMeshCollisionShape(Godot.Mesh mesh, bool convex)
	{
		Vector3[] faces = mesh.GetFaces();
		if (convex) return new ConvexPolygonShape3D { Points = faces };
		var shape = new ConcavePolygonShape3D();
		shape.SetFaces(faces);
		return shape;
	}

	private static IEnumerable<MeshInstance3D> GetMeshInstances(Node root)
	{
		// Packed primitives can use MeshInstance3D as the scene root. The
		// generic descendant walk intentionally omits that root node.
		if (root is MeshInstance3D rootMesh && rootMesh.Mesh != null) yield return rootMesh;
		foreach (Node node in GetDescendantsInternal(root))
			if (node is MeshInstance3D meshInstance && meshInstance.Mesh != null)
				yield return meshInstance;
	}

	public override Aabb GetSelfBound()
	{
		Aabb? bounds = null;

		foreach (MeshInstance3D v3d in _meshInstances)
		{

			if (!v3d.IsVisibleInTree())
			{
				continue;
			}

			if (IsExcludedFromBounds(v3d))
			{
				continue;
			}

			if (!v3d.IsInsideTree())
			{
				continue;
			}

			Aabb vBounds = v3d.GlobalTransform * v3d.GetAabb();
			if (vBounds.Size == Vector3.Zero)
			{
				continue;
			}

			if (bounds == null)
			{
				bounds = vBounds;
			}
			else
			{
				bounds = bounds.Value.Merge(vBounds);
			}
		}

		return bounds ?? default;
	}

	internal override void OnNodeSizeChanged(Vector3 newSize)
	{
		_meshContainer.Scale = newSize * _robloxMeshScale;
	}

	private Vector3 _robloxMeshScale = Vector3.One;
	internal void ApplyRobloxMeshModifier(Vector3 scale, Vector3 offset)
	{
		_robloxMeshScale = scale;
		if (_meshContainer == null) return;
		_meshContainer.Scale = NodeSize * scale;
		_meshContainer.Position = offset;
	}

	internal void ApplyRobloxMeshAssets(string meshId, string textureId, Vector3 vertexColor)
	{
		RobloxVertexColor = vertexColor;
		if (!string.Equals(RobloxMeshId, meshId, StringComparison.Ordinal)) RobloxMeshId = meshId;
		if (!string.Equals(RobloxTextureId, textureId, StringComparison.Ordinal)) RobloxTextureId = textureId;
	}

	private void SetRobloxTexture(long? id)
	{
		if (_robloxTextureAsset != null)
		{
			if (_robloxTextureLoadedHandler != null) _robloxTextureAsset.ResourceLoaded -= _robloxTextureLoadedHandler;
			if (_robloxTextureDeletedHandler != null) _robloxTextureAsset.Deleted -= _robloxTextureDeletedHandler;
			_robloxTextureAsset.UnlinkFrom(this);
			_robloxTextureAsset = null;
		}
		int generation = unchecked(++_robloxTextureGeneration);
		_robloxTextureLoadedHandler = null;
		_robloxTextureDeletedHandler = null;
		_robloxTexture = null;
		if (!id.HasValue) { ApplyRobloxTexture(); return; }
		RobloxImageAsset image = New<RobloxImageAsset>();
		_robloxTextureAsset = image;
		image.LinkTo(this);
		_robloxTextureLoadedHandler = resource => OnRobloxTextureLoaded(image, generation, resource);
		_robloxTextureDeletedHandler = () => OnRobloxTextureDeleted(image, generation);
		image.ResourceLoaded += _robloxTextureLoadedHandler;
		image.Deleted += _robloxTextureDeletedHandler;
		image.RobloxAssetID = id.Value;
		if (image.IsResourceLoaded && image.Resource is Texture2D loaded) OnRobloxTextureLoaded(image, generation, loaded);
		else image.QueueLoadResource();
	}

	private bool IsCurrentRobloxTextureBinding(RobloxImageAsset asset, int generation)
		=> !IsDeleted && !asset.IsDeleted && generation == _robloxTextureGeneration && ReferenceEquals(_robloxTextureAsset, asset);

	private void OnRobloxTextureDeleted(RobloxImageAsset asset, int generation)
	{
		if (!IsDeleted && generation == _robloxTextureGeneration && ReferenceEquals(_robloxTextureAsset, asset)) SetRobloxTexture(null);
	}

	private void OnRobloxTextureLoaded(RobloxImageAsset asset, int generation, Resource resource)
	{
		if (!IsCurrentRobloxTextureBinding(asset, generation)) return;
		OnRobloxTextureLoaded(resource);
	}

	private void OnRobloxTextureLoaded(Resource resource)
	{
		_robloxTexture = resource as Texture2D;
		ApplyRobloxTexture();
	}

	private void ApplyRobloxTexture()
	{
		if (_robloxTexture == null) return;
		foreach (Material material in _materials)
			if (material is StandardMaterial3D standard) standard.AlbedoTexture = _robloxTexture;
	}

	public struct MeshAnimationInfo : IScriptObject
	{
		[ScriptProperty] public string Name { get; set; }
		[ScriptProperty] public double Length { get; set; }
		[ScriptProperty] public bool IsPlaying { get; set; }

		public override readonly int GetHashCode()
		{
			return HashCode.Combine(Name, Length);
		}
	}
}
