// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Datamodel.Resources;
using Polytoria.Enums;
using Polytoria.Scripting.Datatypes;
using System;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class UIImage : UIField
{
	private readonly StyleBoxFlat _robloxBackgroundStyle = new();
	private Panel? _robloxBackgroundPanel;
	private Color _robloxBackgroundColor = Colors.White;
	private Color _robloxBorderColor = Colors.Black;
	private float _robloxBorderSize;
	private int _robloxBorderMode = 2;

	[Editable, ScriptLegacyProperty("BackgroundColor3")]
	public Color RobloxBackgroundColor3
	{
		get => new(_robloxBackgroundColor.R, _robloxBackgroundColor.G, _robloxBackgroundColor.B, 1);
		set { _robloxBackgroundColor = new(value.R, value.G, value.B, _robloxBackgroundColor.A); ApplyRobloxBackgroundStyle(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("BackgroundTransparency")]
	public float RobloxBackgroundTransparency
	{
		get => 1 - _robloxBackgroundColor.A;
		set { if (!float.IsFinite(value)) return; _robloxBackgroundColor.A = 1 - Mathf.Clamp(value, 0, 1); ApplyRobloxBackgroundStyle(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("BorderColor3")]
	public Color RobloxBorderColor3
	{
		get => _robloxBorderColor;
		set { _robloxBorderColor = value; ApplyRobloxBackgroundStyle(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("BorderSizePixel")]
	public float RobloxBorderSizePixel
	{
		get => _robloxBorderSize;
		set { if (!float.IsFinite(value)) return; _robloxBorderSize = Mathf.Max(0, value); ApplyRobloxBackgroundStyle(); OnPropertyChanged(); }
	}
	[Editable]
	public int RobloxBorderModeNative
	{
		get => _robloxBorderMode;
		set
		{
			if (value is < 0 or > 2 || value == _robloxBorderMode) return;
			_robloxBorderMode = value;
			ApplyRobloxBackgroundStyle();
			OnPropertyChanged();
		}
	}
	[ScriptLegacyProperty("BorderMode")]
	public RobloxEnumItem RobloxBorderMode
	{
		get => new("BorderMode", _robloxBorderMode switch { 0 => "Outline", 1 => "Middle", _ => "Inset" }, _robloxBorderMode);
		set => RobloxBorderModeNative = value.Value;
	}

	private void ApplyRobloxBackgroundStyle()
	{
		_robloxBackgroundStyle.BgColor = _robloxBackgroundColor;
		_robloxBackgroundStyle.BorderColor = _robloxBorderColor;
		int border = Mathf.RoundToInt(_robloxBorderSize);
		_robloxBackgroundStyle.BorderWidthLeft = border;
		_robloxBackgroundStyle.BorderWidthRight = border;
		_robloxBackgroundStyle.BorderWidthTop = border;
		_robloxBackgroundStyle.BorderWidthBottom = border;
		_robloxBackgroundStyle.SetExpandMarginAll(_robloxBorderMode switch { 0 => border, 1 => border * 0.5f, _ => 0 });
		if (_robloxBackgroundPanel != null) _robloxBackgroundPanel.QueueRedraw();
	}

	[Editable, ScriptLegacyProperty("Image")]
	public string RobloxImage
	{
		get => ImageID;
		set
		{
			string nextImageId = value ?? "";
			if (string.Equals(_imageID, nextImageId, StringComparison.Ordinal)) return;
			_imageID = nextImageId;
			long? id = RobloxNodeAdapter.ExtractAssetId(_imageID);
			if (!id.HasValue && long.TryParse(_imageID, out long numeric)) id = numeric;
			if (id is > 0)
			{
				RobloxImageAsset image = New<RobloxImageAsset>();
				image.RobloxAssetID = id.Value;
				Image = image;
			}
			else
			{
				Image = null;
				Loading = false;
				_loadedTexture = null;
				if (GodotObject.IsInstanceValid(GDTextureRect)) GDTextureRect.Texture = null;
			}
			OnPropertyChanged();
		}
	}
	[Editable, ScriptLegacyProperty("ImageColor3")]
	public Color RobloxImageColor3
	{
		get => new(Color.R, Color.G, Color.B, 1);
		set => Color = new(value.R, value.G, value.B, Color.A);
	}
	[Editable, ScriptLegacyProperty("ImageTransparency")]
	public float RobloxImageTransparency
	{
		get => 1 - Color.A;
		set { if (float.IsFinite(value)) Color = new(Color.R, Color.G, Color.B, 1 - Mathf.Clamp(value, 0, 1)); }
	}
	public TextureRect GDTextureRect = null!;

	private ImageAsset? _imageAsset;
	private Action<Resource>? _imageLoadedHandler;
	private Action? _imageDeletedHandler;
	private int _imageAssetGeneration;
	private string _imageID = "";
	private ImageTypeEnum _imageType;
	private TextureFilterEnum _textureFilter;
	private Vector2 _textureScale = Vector2.One;
	private Vector2 _textureOffset = Vector2.Zero;
	private Vector2 _robloxImageRectOffset;
	private Vector2 _robloxImageRectSize;
	private Color _color = new(1, 1, 1, 1);
	private ImageStretchModeEnum _stretchMode = ImageStretchModeEnum.Stretch;
	private bool _flipH = false;
	private bool _flipV = false;
	private Texture2D? _loadedTexture;
	private ShaderMaterial? _shaderMaterial;

	[ScriptLegacyProperty("ImageRectOffset")]
	public PTVector2 RobloxImageRectOffset
	{
		get => PTVector2.FromGDClass(_robloxImageRectOffset);
		set => RobloxImageRectOffsetNative = new(value.X, value.Y);
	}
	[Editable]
	public Vector2 RobloxImageRectOffsetNative
	{
		get => _robloxImageRectOffset;
		set { _robloxImageRectOffset = value; ApplyTexture(); OnPropertyChanged(); }
	}

	[ScriptLegacyProperty("ImageRectSize")]
	public PTVector2 RobloxImageRectSize
	{
		get => PTVector2.FromGDClass(_robloxImageRectSize);
		set => RobloxImageRectSizeNative = new(value.X, value.Y);
	}
	[Editable]
	public Vector2 RobloxImageRectSizeNative
	{
		get => _robloxImageRectSize;
		set { _robloxImageRectSize = value; ApplyTexture(); OnPropertyChanged(); }
	}

	private const string UV_SHADER = """
    shader_type canvas_item;
    uniform vec2 texture_scale = vec2(1.0, 1.0);
    uniform vec2 texture_offset = vec2(0.0, 0.0);
    uniform vec4 modulate_color : source_color = vec4(1.0, 1.0, 1.0, 1.0);

    void fragment() {
        vec2 uv = (UV * texture_scale) + texture_offset;
        COLOR = texture(TEXTURE, uv) * modulate_color;
    }
    """;

	[Editable, ScriptProperty, Export]
	public ImageAsset? Image
	{
		get => _imageAsset;
		set
		{
			if (ReferenceEquals(_imageAsset, value)) return;
			int generation = unchecked(++_imageAssetGeneration);
			if (_imageAsset != null)
			{
				if (_imageLoadedHandler != null) _imageAsset.ResourceLoaded -= _imageLoadedHandler;
				if (_imageDeletedHandler != null) _imageAsset.Deleted -= _imageDeletedHandler;
				_imageAsset.UnlinkFrom(this);
			}
			_imageAsset = value;
			_imageLoadedHandler = null;
			_imageDeletedHandler = null;

			SetToDefaultImage();

			if (value != null && IsCurrentImageBinding(value, generation))
			{
				Loading = true;
				value.LinkTo(this);
				_imageLoadedHandler = tex => OnResourceLoaded(value, generation, tex);
				_imageDeletedHandler = () => OnImageAssetDeleted(value, generation);
				value.ResourceLoaded += _imageLoadedHandler;
				value.Deleted += _imageDeletedHandler;

				if (value.IsResourceLoaded && value.Resource != null)
				{
					OnResourceLoaded(value, generation, value.Resource);
				}
				else
				{
					value.QueueLoadResource();
				}
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Use Image instead"), CloneIgnore]
	public string ImageID
	{
		get => _imageID;
		set
		{
			_imageID = value;
			CreatePTImageAsset();
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Use Image instead"), CloneIgnore]
	public ImageTypeEnum ImageType
	{
		get => _imageType;
		set
		{
			_imageType = value;
			CreatePTImageAsset();
		}
	}

	[Editable, ScriptProperty]
	public Vector2 TextureScale
	{
		get => _textureScale;
		set
		{
			_textureScale = value;
			ApplyTexture();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Vector2 TextureOffset
	{
		get => _textureOffset;
		set
		{
			_textureOffset = value;
			ApplyTexture();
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
			ApplyTexture();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public ImageStretchModeEnum StretchMode
	{
		get => _stretchMode;
		set
		{
			_stretchMode = value;
			GDTextureRect.StretchMode = value switch
			{
				ImageStretchModeEnum.Stretch => TextureRect.StretchModeEnum.Scale,
				ImageStretchModeEnum.Centered => TextureRect.StretchModeEnum.KeepAspectCentered,
				ImageStretchModeEnum.Covered => TextureRect.StretchModeEnum.KeepAspectCovered,
				_ => TextureRect.StretchModeEnum.Scale
			};
			OnPropertyChanged();
            // Clients consume the Roblox ordinal (Stretch=0, Fit=3, Crop=4),
            // not the native StretchMode enum's different ordinals.
            OnPropertyChanged(nameof(RobloxScaleTypeNative));
		}
	}

	[Editable]
	public int RobloxScaleTypeNative
	{
		get => StretchMode switch { ImageStretchModeEnum.Centered => 3, ImageStretchModeEnum.Covered => 4, _ => 0 };
		set
		{
			if (value is not (0 or 3 or 4)) throw new ArgumentOutOfRangeException(nameof(value));
			StretchMode = value switch { 3 => ImageStretchModeEnum.Centered, 4 => ImageStretchModeEnum.Covered, _ => ImageStretchModeEnum.Stretch };
		}
	}

	[ScriptLegacyProperty("ScaleType")]
	public RobloxEnumItem RobloxScaleType
	{
		get => new("ScaleType", RobloxScaleTypeNative switch { 3 => "Fit", 4 => "Crop", _ => "Stretch" }, RobloxScaleTypeNative);
		set => RobloxScaleTypeNative = value.Value;
	}

	[Editable, ScriptProperty, DefaultValue(TextureFilterEnum.Linear)]
	public TextureFilterEnum TextureFilter
	{
		get => _textureFilter;
		set
		{
			_textureFilter = value;
			GDTextureRect.TextureFilter = value switch
			{
				TextureFilterEnum.Nearest => CanvasItem.TextureFilterEnum.Nearest,
				TextureFilterEnum.NearestNoMipmaps => CanvasItem.TextureFilterEnum.Nearest,
				TextureFilterEnum.Linear => CanvasItem.TextureFilterEnum.Linear,
				TextureFilterEnum.LinearNoMipmaps => CanvasItem.TextureFilterEnum.Linear,
				_ => throw new IndexOutOfRangeException("Texture filter mode out of range"),
			};
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool FlipHorizontal
	{
		get => _flipH;
		set
		{
			_flipH = value;
			GDTextureRect.FlipH = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool FlipVertical
	{
		get => _flipV;
		set
		{
			_flipV = value;
			GDTextureRect.FlipV = value;
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public bool Loading { get; private set; } = false;

	private void CreatePTImageAsset()
	{
		if (!uint.TryParse(_imageID, out uint result))
		{
			SetToDefaultImage();
			return;
		}
		PTImageAsset polyImg = New<PTImageAsset>();
		Image = polyImg;
		polyImg.ImageType = _imageType;
		polyImg.ImageID = result;
	}

	public override Node CreateGDNode()
	{
		return new TextureRect();
	}

	public override void InitGDNode()
	{
		GDTextureRect = (TextureRect)GDNode;
		GDTextureRect.ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize;
		base.InitGDNode();
	}

	public override void Init()
	{
		base.Init();
		_robloxBackgroundPanel = new Panel
		{
			Name = "RobloxImageBackground",
			ShowBehindParent = true,
			MouseFilter = Control.MouseFilterEnum.Ignore,
			AnchorRight = 1,
			AnchorBottom = 1,
		};
		_robloxBackgroundPanel.AddThemeStyleboxOverride("panel", _robloxBackgroundStyle);
		GDTextureRect.AddChild(_robloxBackgroundPanel);
		ApplyRobloxBackgroundStyle();
		IgnoreMouse = true;
		StretchMode = ImageStretchModeEnum.Stretch;
	}

	private void ApplyTexture()
	{
		if (_loadedTexture == null) return;
		Vector2 effectiveScale = _textureScale;
		Vector2 effectiveOffset = _textureOffset;
		Vector2 textureSize = _loadedTexture.GetSize();
		if (_robloxImageRectSize.X > 0 && _robloxImageRectSize.Y > 0 && textureSize.X > 0 && textureSize.Y > 0)
		{
			effectiveScale *= _robloxImageRectSize / textureSize;
			effectiveOffset += _robloxImageRectOffset / textureSize;
		}

		if (effectiveScale == Vector2.One && effectiveOffset == Vector2.Zero)
		{
			GDTextureRect.Material = null;
			GDTextureRect.Texture = _loadedTexture;
			GDTextureRect.SelfModulate = _color;
			return;
		}

		if (_shaderMaterial == null)
		{
			Shader shader = new();
			shader.Code = UV_SHADER;
			_shaderMaterial = new ShaderMaterial();
			_shaderMaterial.Shader = shader;
		}

		_shaderMaterial.SetShaderParameter("texture_scale", effectiveScale);
		_shaderMaterial.SetShaderParameter("texture_offset", effectiveOffset);
		_shaderMaterial.SetShaderParameter("modulate_color", _color);
		GDTextureRect.SelfModulate = new Color(1, 1, 1, 1);
		GDTextureRect.Texture = _loadedTexture;
		GDTextureRect.TextureRepeat = CanvasItem.TextureRepeatEnum.Enabled;
		GDTextureRect.Material = _shaderMaterial;
	}

	private void SetToDefaultImage()
	{
		_loadedTexture = GD.Load<Texture2D>("res://assets/textures/client/ui/DefaultImage.png");
		ApplyTexture();
	}

	public override void PreDelete()
	{
		unchecked { _imageAssetGeneration++; }
		if (_imageAsset != null)
		{
			if (_imageLoadedHandler != null) _imageAsset.ResourceLoaded -= _imageLoadedHandler;
			if (_imageDeletedHandler != null) _imageAsset.Deleted -= _imageDeletedHandler;
			_imageAsset.UnlinkFrom(this);
		}
		_imageAsset = null;
		_imageLoadedHandler = null;
		_imageDeletedHandler = null;
		base.PreDelete();
	}

	private bool IsCurrentImageBinding(ImageAsset asset, int generation)
		=> !IsDeleted && !asset.IsDeleted && generation == _imageAssetGeneration && ReferenceEquals(_imageAsset, asset);

	private void OnImageAssetDeleted(ImageAsset asset, int generation)
	{
		if (!IsDeleted && generation == _imageAssetGeneration && ReferenceEquals(_imageAsset, asset)) Image = null;
	}

	private void OnResourceLoaded(ImageAsset asset, int generation, Resource tex)
	{
		if (!IsCurrentImageBinding(asset, generation)) return;
		OnResourceLoaded(tex);
	}

	private void OnResourceLoaded(Resource tex)
	{
		_loadedTexture = (Texture2D)tex;
		ApplyTexture();
		Loading = false;
	}

	[ScriptEnum]
	public enum ImageStretchModeEnum
	{
		Stretch,
		Centered,
		Covered,
	}
}
