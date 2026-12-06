// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Datamodel.Resources;
using Polytoria.Enums;
using Polytoria.Scripting;
using Polytoria.Scripting.Datatypes;
using System;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class UIButton : UILabel
{
	private bool _robloxAutoButtonColor = true;
	private bool _robloxModal;
	private bool _robloxSelected;
	[Editable, ScriptLegacyProperty("AutoButtonColor")]
	public bool RobloxAutoButtonColor
	{
		get => _robloxAutoButtonColor;
		set { _robloxAutoButtonColor = value; ApplyRobloxButtonState(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("Modal")]
	public bool RobloxModal { get => _robloxModal; set { _robloxModal = value; OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("Selected")]
	public bool RobloxSelected
	{
		get => _robloxSelected;
		set
		{
			_robloxSelected = value;
			if (NodeControl != null) { if (value) NodeControl.GrabFocus(); else NodeControl.ReleaseFocus(); }
			OnPropertyChanged();
		}
	}
	private string _robloxImage = "";
	private Color _robloxImageColor = Colors.White;
	private ImageAsset? _robloxImageAsset;
	private Action<Resource>? _robloxImageLoadedHandler;
	private Action? _robloxImageDeletedHandler;
	private int _robloxImageGeneration;
	private TextureRect? _robloxImageRect;
	private Texture2D? _robloxLoadedTexture;
	private Vector2 _robloxImageRectOffset;
	private Vector2 _robloxImageRectSize;
	private bool _robloxHovered;
	private bool _robloxPressed;
	private RobloxInputObject? _lastRobloxInputEnded;
	[Editable, ScriptLegacyProperty("Image")]
	public string RobloxImage
	{
		get => _robloxImage;
		set
		{
			string nextImage = value ?? "";
			if (string.Equals(_robloxImage, nextImage, System.StringComparison.Ordinal)) return;
			_robloxImage = nextImage;
			long? assetId = RobloxNodeAdapter.ExtractAssetId(_robloxImage);
			if (!assetId.HasValue && long.TryParse(_robloxImage, out long numeric)) assetId = numeric;
			SetRobloxImageAsset(assetId is > 0 ? assetId : null);
			OnPropertyChanged();
		}
	}
	[Editable, ScriptLegacyProperty("ImageColor3")]
	public Color RobloxImageColor3
	{
		get => new(_robloxImageColor.R, _robloxImageColor.G, _robloxImageColor.B, 1);
		set { _robloxImageColor = new(value.R, value.G, value.B, _robloxImageColor.A); ApplyRobloxImageColor(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("ImageTransparency")]
	public float RobloxImageTransparency
	{
		get => 1 - _robloxImageColor.A;
		set { if (!float.IsFinite(value)) return; _robloxImageColor.A = 1 - Mathf.Clamp(value, 0, 1); ApplyRobloxImageColor(); OnPropertyChanged(); }
	}
	[ScriptLegacyProperty("ImageRectOffset")]
	public PTVector2 RobloxImageRectOffset { get => PTVector2.FromGDClass(_robloxImageRectOffset); set => RobloxImageRectOffsetNative = new(value.X, value.Y); }
	[Editable]
	public Vector2 RobloxImageRectOffsetNative { get => _robloxImageRectOffset; set { _robloxImageRectOffset = value; ApplyRobloxImageRegion(); OnPropertyChanged(); } }
	[ScriptLegacyProperty("ImageRectSize")]
	public PTVector2 RobloxImageRectSize { get => PTVector2.FromGDClass(_robloxImageRectSize); set => RobloxImageRectSizeNative = new(value.X, value.Y); }
	[Editable]
	public Vector2 RobloxImageRectSizeNative { get => _robloxImageRectSize; set { _robloxImageRectSize = value; ApplyRobloxImageRegion(); OnPropertyChanged(); } }
	private Color _pressedColor = new(0.6f, 0.6f, 0.6f, 1);
	private Color _hoverColor = new(0.8f, 0.8f, 0.8f, 1);
	private Color _normalColor = new(1f, 1f, 1f, 1);
	[ScriptProperty] public PTSignal Clicked { get; private set; } = new();
	[ScriptLegacyProperty("MouseButton1Click")] public PTSignal RobloxMouseButton1Click => Clicked;
	[ScriptLegacyProperty("Activated")] public PTSignal RobloxActivated { get; private set; } = new();

	public override void Init()
	{
		_robloxImageRect = new TextureRect
		{
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
			StretchMode = TextureRect.StretchModeEnum.Scale,
			MouseFilter = Control.MouseFilterEnum.Ignore,
		};
		GDNode.AddChild(_robloxImageRect, false, @internal: Node.InternalMode.Back);
		_robloxImageRect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
		ApplyRobloxImageColor();
		base.Init();
		NodeControl.MouseDefaultCursorShape = Godot.Control.CursorShape.PointingHand;
		NodeControl.FocusMode = Control.FocusModeEnum.None;

		MouseDown.Connect(() =>
		{
			_robloxPressed = true;
			ApplyRobloxButtonState();
		});

		RobloxInputEnded.Connect(input => _lastRobloxInputEnded = input as RobloxInputObject);
		MouseUp.Connect(() =>
		{
			bool activate = _robloxPressed && RobloxActive && Visible;
			_robloxPressed = false;
			ApplyRobloxButtonState();
			if (activate)
			{
				Clicked.Invoke();
				Vector2 position = NodeControl.GetGlobalMousePosition();
				var input = _lastRobloxInputEnded ?? new RobloxInputObject
				{
					UserInputType = RobloxEnumLibrary.CreateItem("UserInputType", "MouseButton1"),
					UserInputState = RobloxEnumLibrary.CreateItem("UserInputState", "End"),
					KeyCode = RobloxEnumLibrary.CreateItem("KeyCode", "Unknown"),
					Position = PTVector3.FromGDClass(new Vector3(position.X, position.Y, 0)),
				};
				RobloxActivated.Invoke(input, 1);
			}
			_lastRobloxInputEnded = null;
		});

		MouseEnter.Connect(() =>
		{
			_robloxHovered = true;
			ApplyRobloxButtonState();
		});

		MouseExit.Connect(() =>
		{
			_robloxHovered = false;
			_robloxPressed = false;
			ApplyRobloxButtonState();
		});
	}

	private void SetRobloxImageAsset(long? id)
	{
		int generation = unchecked(++_robloxImageGeneration);
		if (_robloxImageAsset != null)
		{
			if (_robloxImageLoadedHandler != null) _robloxImageAsset.ResourceLoaded -= _robloxImageLoadedHandler;
			if (_robloxImageDeletedHandler != null) _robloxImageAsset.Deleted -= _robloxImageDeletedHandler;
			_robloxImageAsset.UnlinkFrom(this);
			_robloxImageAsset = null;
		}
		_robloxImageLoadedHandler = null;
		_robloxImageDeletedHandler = null;
		if (!id.HasValue)
		{
			_robloxLoadedTexture = null;
			if (_robloxImageRect != null) _robloxImageRect.Texture = null;
			return;
		}
		RobloxImageAsset image = New<RobloxImageAsset>();
		image.RobloxAssetID = id.Value;
		_robloxImageAsset = image;
		image.LinkTo(this);
		_robloxImageLoadedHandler = resource => OnRobloxImageLoaded(image, generation, resource);
		_robloxImageDeletedHandler = () => OnRobloxImageDeleted(image, generation);
		image.ResourceLoaded += _robloxImageLoadedHandler;
		image.Deleted += _robloxImageDeletedHandler;
		if (image.IsResourceLoaded && image.Resource != null) OnRobloxImageLoaded(image, generation, image.Resource);
		else image.QueueLoadResource();
	}

	private bool IsCurrentRobloxImageBinding(ImageAsset asset, int generation)
		=> !IsDeleted && !asset.IsDeleted && generation == _robloxImageGeneration && ReferenceEquals(_robloxImageAsset, asset);

	private void OnRobloxImageDeleted(ImageAsset asset, int generation)
	{
		if (!IsDeleted && generation == _robloxImageGeneration && ReferenceEquals(_robloxImageAsset, asset)) SetRobloxImageAsset(null);
	}

	private void OnRobloxImageLoaded(ImageAsset asset, int generation, Resource resource)
	{
		if (!IsCurrentRobloxImageBinding(asset, generation)) return;
		OnRobloxImageLoaded(resource);
	}

	private void OnRobloxImageLoaded(Resource resource)
	{
		_robloxLoadedTexture = resource as Texture2D;
		ApplyRobloxImageRegion();
	}

	private void ApplyRobloxImageRegion()
	{
		if (_robloxImageRect == null || _robloxLoadedTexture == null) return;
		bool enabled = _robloxImageRectSize.X > 0 && _robloxImageRectSize.Y > 0;
		_robloxImageRect.Texture = enabled
			? new AtlasTexture { Atlas = _robloxLoadedTexture, Region = new(_robloxImageRectOffset, _robloxImageRectSize) }
			: _robloxLoadedTexture;
	}

	private void ApplyRobloxImageColor()
	{
		if (_robloxImageRect != null) _robloxImageRect.SelfModulate = _robloxImageColor;
	}

	private void ApplyRobloxButtonState()
	{
		if (NodeControl == null) return;
		if (!_robloxAutoButtonColor) { NodeControl.Modulate = _normalColor; return; }
		if (!RobloxActive) NodeControl.Modulate = new(_normalColor.R * .65f, _normalColor.G * .65f, _normalColor.B * .65f, _normalColor.A);
		else if (_robloxPressed) NodeControl.Modulate = _pressedColor;
		else if (_robloxHovered) NodeControl.Modulate = _hoverColor;
		else NodeControl.Modulate = _normalColor;
	}

	protected override void OnInteractionStateChanged()
	{
		if (!RobloxActive) _robloxPressed = false;
		ApplyRobloxButtonState();
	}

	public override void PreDelete()
	{
		unchecked { _robloxImageGeneration++; }
		if (_robloxImageAsset != null)
		{
			if (_robloxImageLoadedHandler != null) _robloxImageAsset.ResourceLoaded -= _robloxImageLoadedHandler;
			if (_robloxImageDeletedHandler != null) _robloxImageAsset.Deleted -= _robloxImageDeletedHandler;
			_robloxImageAsset.UnlinkFrom(this);
		}
		_robloxImageAsset = null;
		_robloxImageLoadedHandler = null;
		_robloxImageDeletedHandler = null;
		base.PreDelete();
	}
}
