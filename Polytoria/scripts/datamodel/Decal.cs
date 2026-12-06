// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Datamodel.Resources;
using Polytoria.Enums;

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class Decal : Dynamic
{
	private ImageAsset? _asset;
	private System.Action<Resource>? _assetLoadedHandler;
	private System.Action? _assetDeletedHandler;
	private long _assetGeneration;
	private Godot.Decal _decal = null!;

	private Color _color = new(1, 1, 1);
	private float _energy;
	private string _robloxTexture = "";
	private int _robloxFaceValue = 5;
	private float _robloxStudsPerTileU = 2;
	private float _robloxStudsPerTileV = 2;

	[Editable, ScriptLegacyProperty("Texture")]
	public string RobloxTexture
	{
		get => _robloxTexture;
		set
		{
			_robloxTexture = value ?? "";
			long? assetId = RobloxNodeAdapter.ExtractAssetId(_robloxTexture);
			if (!assetId.HasValue && long.TryParse(_robloxTexture, out long numeric)) assetId = numeric;
			if (assetId is > 0)
			{
				RobloxImageAsset image = New<RobloxImageAsset>();
				image.RobloxAssetID = assetId.Value;
				Image = image;
			}
			else Image = null;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptLegacyProperty("Color3")]
	public Color RobloxColor3
	{
		get => new(Color.R, Color.G, Color.B, 1);
		set => Color = new(value.R, value.G, value.B, Color.A);
	}

	[Editable, ScriptLegacyProperty("Transparency")]
	public float RobloxTransparency
	{
		get => 1 - Color.A;
		set { if (!float.IsFinite(value)) return; Color = new(Color.R, Color.G, Color.B, 1 - Mathf.Clamp(value, 0, 1)); }
	}

	[Editable]
	public int RobloxFaceValue
	{
		get => _robloxFaceValue;
		set { _robloxFaceValue = value; ApplyRobloxFace(); ApplyMeshProjection(NodeSize); OnPropertyChanged(); }
	}

	[ScriptLegacyProperty("Face")]
	public RobloxEnumItem RobloxFace
	{
		get => new("NormalId", FaceName(_robloxFaceValue), _robloxFaceValue);
		set => RobloxFaceValue = value.Value;
	}

	[Editable, ScriptLegacyProperty("StudsPerTileU")]
	public float RobloxStudsPerTileU { get => _robloxStudsPerTileU; set { if (!float.IsFinite(value)) return; _robloxStudsPerTileU = Mathf.Max(.01f, value); OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("StudsPerTileV")]
	public float RobloxStudsPerTileV { get => _robloxStudsPerTileV; set { if (!float.IsFinite(value)) return; _robloxStudsPerTileV = Mathf.Max(.01f, value); OnPropertyChanged(); } }

	[Editable, ScriptProperty]
	public ImageAsset? Image
	{
		get => _asset;
		set
		{
			if (ReferenceEquals(_asset, value)) return;
			long generation = ++_assetGeneration;
			if (_asset != null)
			{
				_asset.ResourceLoaded -= _assetLoadedHandler;
				_asset.Deleted -= _assetDeletedHandler;
				_asset.UnlinkFrom(this);
			}
			_asset = value;
			_assetLoadedHandler = null;
			_assetDeletedHandler = null;
			OnResourceLoaded(null);
			if (_asset != null)
			{
				_asset.LinkTo(this);
				ImageAsset requestedAsset = _asset;
				_assetLoadedHandler = resource =>
				{
					if (!IsDeleted && !requestedAsset.IsDeleted && generation == _assetGeneration && ReferenceEquals(_asset, requestedAsset))
						OnResourceLoaded(resource);
				};
				_asset.ResourceLoaded += _assetLoadedHandler;
				_assetDeletedHandler = () =>
				{
					if (!IsDeleted && generation == _assetGeneration && ReferenceEquals(_asset, requestedAsset)) Image = null;
				};
				_asset.Deleted += _assetDeletedHandler;
				if (_asset.IsResourceLoaded && _asset.Resource != null)
				{
					_assetLoadedHandler(_asset.Resource);
				}
				else
				{
					_asset.QueueLoadResource();
				}
			}
			OnPropertyChanged();
		}
	}


	[Editable, ScriptProperty, DefaultValue(1)]
	public float Energy
	{
		get => _energy;
		set
		{
			_energy = value;
			_decal.EmissionEnergy = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color Color
	{
		get => _color;
		set
		{
			_color = value;
			_decal.Modulate = value;
			OnPropertyChanged();
		}
	}

	public override void Init()
	{
		_decal = new()
		{
			Size = Vector3.One,
			CullMask = 1
		};
		GDNode.AddChild(_decal, @internal: Node.InternalMode.Back);
		ApplyRobloxFace();
		ApplyMeshProjection(NodeSize);
		Energy = 1;

		base.Init();
	}

	internal override void OnNodeSizeChanged(Vector3 newSize)
	{
		ApplyMeshProjection(newSize);
		base.OnNodeSizeChanged(newSize);
	}

	internal void RefreshMeshProjection() => ApplyMeshProjection(NodeSize);

	private void ApplyMeshProjection(Vector3 inheritedSize)
	{
		if (_decal == null) return;
		if (Parent is Part part && part.HasBuiltinHeadVisual)
		{
			var scale = part.BuiltinHeadScale;
			_decal.Scale = new(Mathf.Abs(scale.X), Mathf.Abs(scale.Y), Mathf.Abs(scale.Z));
			_decal.Position = part.BuiltinHeadOffset;
			return;
		}
		var projection = RobloxFaceProjection(_robloxFaceValue, inheritedSize);
		_decal.Scale = projection.Scale;
		_decal.Position = projection.Position;
	}

	internal static (Vector3 Position, Vector3 Scale) RobloxFaceProjection(int face, Vector3 inheritedSize)
	{
		var size = inheritedSize.Abs();
		return face switch
		{
			// Godot decals project from their local +Y side toward -Y. Put that
			// side on the selected Roblox face, and make local Y the depth axis.
			0 => (new(-size.X * 0.5f, 0, 0), new(size.Y, size.X, size.Z)), // Right (native -X)
			1 => (new(0, size.Y * 0.5f, 0), size),                       // Top
			2 => (new(0, 0, size.Z * 0.5f), new(size.X, size.Z, size.Y)), // Back
			3 => (new(size.X * 0.5f, 0, 0), new(size.Y, size.X, size.Z)), // Left (native +X)
			4 => (new(0, -size.Y * 0.5f, 0), size),                      // Bottom
			_ => (new(0, 0, -size.Z * 0.5f), new(size.X, size.Z, size.Y)), // Front
		};
	}

	public override void PreDelete()
	{
		++_assetGeneration;
		if (_asset != null)
		{
			_asset.ResourceLoaded -= _assetLoadedHandler;
			_asset.Deleted -= _assetDeletedHandler;
			_asset.UnlinkFrom(this);
		}
		_asset = null;
		_assetLoadedHandler = null;
		_assetDeletedHandler = null;
		base.PreDelete();
	}

	private void OnResourceLoaded(Resource? tex)
	{
		if (_decal != null) _decal.TextureAlbedo = (Texture2D?)tex ?? null;
	}

	private void ApplyRobloxFace()
	{
		if (_decal == null) return;
		_decal.RotationDegrees = _robloxFaceValue switch
		{
			0 => new(0, 0, 90),    // Right (Roblox +X becomes native -X)
			1 => new(0, 0, 0),     // Top
			2 => new(90, 0, 0),    // Back
			3 => new(0, 0, -90),   // Left (Roblox -X becomes native +X)
			4 => new(180, 0, 0),   // Bottom
			_ => new(-90, 0, 0),   // Front
		};
	}

	private static string FaceName(int value) => value switch
	{
		0 => "Right", 1 => "Top", 2 => "Back", 3 => "Left", 4 => "Bottom", _ => "Front",
	};
}
