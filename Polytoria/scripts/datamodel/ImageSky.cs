// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Resources;
using Polytoria.Enums;
using Polytoria.Compatibility.Roblox;
using System;
using Obsolete = Polytoria.Attributes.ObsoleteAttribute;

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class ImageSky : Sky
{
	private string _robloxSkyboxBk = "";
	private string _robloxSkyboxDn = "";
	private string _robloxSkyboxFt = "";
	private string _robloxSkyboxLf = "";
	private string _robloxSkyboxRt = "";
	private string _robloxSkyboxUp = "";

	[SaveInclude, Editable, ScriptLegacyProperty("SkyboxBk")] public string RobloxSkyboxBk { get => _robloxSkyboxBk; set { _robloxSkyboxBk = value ?? ""; BackImage = RobloxImage(_robloxSkyboxBk); OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("SkyboxDn")] public string RobloxSkyboxDn { get => _robloxSkyboxDn; set { _robloxSkyboxDn = value ?? ""; BottomImage = RobloxImage(_robloxSkyboxDn); OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("SkyboxFt")] public string RobloxSkyboxFt { get => _robloxSkyboxFt; set { _robloxSkyboxFt = value ?? ""; FrontImage = RobloxImage(_robloxSkyboxFt); OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("SkyboxLf")] public string RobloxSkyboxLf { get => _robloxSkyboxLf; set { _robloxSkyboxLf = value ?? ""; LeftImage = RobloxImage(_robloxSkyboxLf); OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("SkyboxRt")] public string RobloxSkyboxRt { get => _robloxSkyboxRt; set { _robloxSkyboxRt = value ?? ""; RightImage = RobloxImage(_robloxSkyboxRt); OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("SkyboxUp")] public string RobloxSkyboxUp { get => _robloxSkyboxUp; set { _robloxSkyboxUp = value ?? ""; TopImage = RobloxImage(_robloxSkyboxUp); OnPropertyChanged(); } }
	private bool _robloxCelestialBodiesShown = true;
	private float _robloxMoonAngularSize = 11, _robloxSunAngularSize = 21;
	private int _robloxStarCount = 3000;
	[SaveInclude, Editable, ScriptLegacyProperty("CelestialBodiesShown")] public bool RobloxCelestialBodiesShown { get => _robloxCelestialBodiesShown; set { _robloxCelestialBodiesShown = value; OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("MoonAngularSize")] public float RobloxMoonAngularSize { get => _robloxMoonAngularSize; set { _robloxMoonAngularSize = float.IsFinite(value) ? Math.Clamp(value,0,180) : 11; OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("SunAngularSize")] public float RobloxSunAngularSize { get => _robloxSunAngularSize; set { _robloxSunAngularSize = float.IsFinite(value) ? Math.Clamp(value,0,180) : 21; OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("StarCount")] public int RobloxStarCount { get => _robloxStarCount; set { _robloxStarCount = Math.Clamp(value,0,10000); OnPropertyChanged(); } }
	private Vector3 _robloxSkyboxOrientation;
	private string _robloxSunTextureId = "", _robloxMoonTextureId = "";
	[SaveInclude, Editable, ScriptLegacyProperty("SkyboxOrientation")] public Vector3 RobloxSkyboxOrientation { get => _robloxSkyboxOrientation; set { _robloxSkyboxOrientation = value.IsFinite() ? value : Vector3.Zero; OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("SunTextureId")] public string RobloxSunTextureId { get => _robloxSunTextureId; set { _robloxSunTextureId = value ?? ""; OnPropertyChanged(); } }
	[SaveInclude, Editable, ScriptLegacyProperty("MoonTextureId")] public string RobloxMoonTextureId { get => _robloxMoonTextureId; set { _robloxMoonTextureId = value ?? ""; OnPropertyChanged(); } }

	private RobloxImageAsset? RobloxImage(string source)
	{
		long? assetID = RobloxNodeAdapter.ExtractAssetId(source);
		if (!assetID.HasValue && long.TryParse(source, out long numeric)) assetID = numeric;
		if (assetID is not > 0) return null;
		RobloxImageAsset image = New<RobloxImageAsset>();
		image.RobloxAssetID = assetID.Value;
		return image;
	}
	private readonly Texture2D _empty = GD.Load<Texture2D>("res://assets/textures/empty.png");
	private static readonly Shader _linearShader = GD.Load<Shader>("res://resources/shaders/imagesky_linear.gdshader");
	private static readonly Shader _nearestShader = GD.Load<Shader>("res://resources/shaders/imagesky_nearest.gdshader");

	private int _topId = 14168;
	private int _bottomId = 14166;
	private int _leftId = 14154;
	private int _rightId = 14155;
	private int _frontId = 14153;
	private int _backId = 14151;
	private sealed class ImageBinding
	{
		public ImageAsset? Asset;
		public Action<Resource>? Handler;
		public Action? DeletedHandler;
		public long Generation;
	}
	private readonly ImageBinding _topImage = new();
	private readonly ImageBinding _bottomImage = new();
	private readonly ImageBinding _leftImage = new();
	private readonly ImageBinding _rightImage = new();
	private readonly ImageBinding _frontImage = new();
	private readonly ImageBinding _backImage = new();
	private TextureFilterEnum _textureFilter = TextureFilterEnum.Linear;

	[Editable, ScriptProperty]
	public ImageAsset? TopImage
	{
		get => _topImage.Asset;
		set => SetImage(_topImage, value, "top");
	}

	[Editable, ScriptProperty]
	public ImageAsset? BottomImage
	{
		get => _bottomImage.Asset;
		set => SetImage(_bottomImage, value, "bottom");
	}

	[Editable, ScriptProperty]
	public ImageAsset? LeftImage
	{
		get => _leftImage.Asset;
		set => SetImage(_leftImage, value, "left");
	}

	[Editable, ScriptProperty]
	public ImageAsset? RightImage
	{
		get => _rightImage.Asset;
		set => SetImage(_rightImage, value, "right");
	}

	[Editable, ScriptProperty]
	public ImageAsset? FrontImage
	{
		get => _frontImage.Asset;
		set => SetImage(_frontImage, value, "front");
	}

	[Editable, ScriptProperty]
	public ImageAsset? BackImage
	{
		get => _backImage.Asset;
		set => SetImage(_backImage, value, "back");
	}

	private void SetImage(ImageBinding binding, ImageAsset? value, string parameter)
	{
		if (ReferenceEquals(binding.Asset, value)) return;
		DetachImage(binding);
		binding.Asset = value;
		long generation = ++binding.Generation;
		_mat.SetShaderParameter(parameter, _empty);
		if (value != null)
		{
			value.LinkTo(this);
			Action<Resource> handler = resource =>
			{
				if (!IsDeleted && !value.IsDeleted && generation == binding.Generation
					&& ReferenceEquals(binding.Asset, value))
					_mat.SetShaderParameter(parameter, (Texture2D)resource);
			};
			binding.Handler = handler;
			value.ResourceLoaded += handler;
			Action deletedHandler = () =>
			{
				if (!IsDeleted && generation == binding.Generation && ReferenceEquals(binding.Asset, value))
					SetImage(binding, null, parameter);
			};
			binding.DeletedHandler = deletedHandler;
			value.Deleted += deletedHandler;
			if (value.IsResourceLoaded && value.Resource != null) handler(value.Resource);
			else value.QueueLoadResource();
		}
		OnPropertyChanged();
	}

	private void DetachImage(ImageBinding binding)
	{
		binding.Generation++;
		if (binding.Asset is not { } asset) { binding.Handler = null; binding.DeletedHandler = null; return; }
		if (binding.Handler is { } handler) asset.ResourceLoaded -= handler;
		if (binding.DeletedHandler is { } deletedHandler) asset.Deleted -= deletedHandler;
		asset.UnlinkFrom(this);
		binding.Asset = null;
		binding.Handler = null;
		binding.DeletedHandler = null;
	}

	private void DetachImages()
	{
		DetachImage(_topImage); DetachImage(_bottomImage); DetachImage(_leftImage);
		DetachImage(_rightImage); DetachImage(_frontImage); DetachImage(_backImage);
	}

	public override void PreDelete()
	{
		DetachImages();
		base.PreDelete();
	}

	[Editable, ScriptProperty]
	public TextureFilterEnum TextureFilter
	{
		get => _textureFilter;
		set
		{
			_textureFilter = value;
			RebuildMaterial();
			Root.Lighting.ApplySky(this);
			OnPropertyChanged();
		}
	}

	[Editable, Obsolete("Use Image instead"), NoSync, ScriptLegacyProperty(nameof(TopId))]
	public int TopId
	{
		get => _topId;
		set
		{
			_topId = value;
			TopImage = Root.Assets.NewPTImage((uint)value);
			OnPropertyChanged();
		}
	}

	[Editable, Obsolete("Use Image instead"), NoSync, ScriptLegacyProperty(nameof(BottomId))]
	public int BottomId
	{
		get => _bottomId;
		set
		{
			_bottomId = value;
			BottomImage = Root.Assets.NewPTImage((uint)value);
			OnPropertyChanged();
		}
	}

	[Editable, Obsolete("Use Image instead"), NoSync, ScriptLegacyProperty(nameof(LeftId))]
	public int LeftId
	{
		get => _leftId;
		set
		{
			_leftId = value;
			LeftImage = Root.Assets.NewPTImage((uint)value);
			OnPropertyChanged();
		}
	}

	[Editable, Obsolete("Use Image instead"), NoSync, ScriptLegacyProperty(nameof(RightId))]
	public int RightId
	{
		get => _rightId;
		set
		{
			_rightId = value;
			RightImage = Root.Assets.NewPTImage((uint)value);
			OnPropertyChanged();
		}
	}

	[Editable, Obsolete("Use Image instead"), NoSync, ScriptLegacyProperty(nameof(FrontId))]
	public int FrontId
	{
		get => _frontId;
		set
		{
			_frontId = value;
			FrontImage = Root.Assets.NewPTImage((uint)value);
			OnPropertyChanged();
		}
	}

	[Editable, Obsolete("Use Image instead"), NoSync, ScriptLegacyProperty(nameof(BackId))]
	public int BackId
	{
		get => _backId;
		set
		{
			_backId = value;
			BackImage = Root.Assets.NewPTImage((uint)value);
			OnPropertyChanged();
		}
	}

	private ShaderMaterial _mat = null!;

	private void RebuildMaterial()
	{
		var shader = _textureFilter is TextureFilterEnum.Nearest || _textureFilter is TextureFilterEnum.NearestNoMipmaps ? _nearestShader : _linearShader;
		_mat = new() { Shader = shader };
		SkyMaterial = _mat;
		ApplyTextures();
	}

	private void ApplyTextures()
	{
		_mat.SetShaderParameter("top", (Texture2D?)(_topImage.Asset?.Resource) ?? _empty);
		_mat.SetShaderParameter("bottom", (Texture2D?)(_bottomImage.Asset?.Resource) ?? _empty);
		_mat.SetShaderParameter("left", (Texture2D?)(_leftImage.Asset?.Resource) ?? _empty);
		_mat.SetShaderParameter("right", (Texture2D?)(_rightImage.Asset?.Resource) ?? _empty);
		_mat.SetShaderParameter("front", (Texture2D?)(_frontImage.Asset?.Resource) ?? _empty);
		_mat.SetShaderParameter("back", (Texture2D?)(_backImage.Asset?.Resource) ?? _empty);
	}

	public override void Init()
	{
		RebuildMaterial();
		base.Init();
	}
}
