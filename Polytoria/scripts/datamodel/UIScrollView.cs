// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Client.UI;
using Polytoria.Compatibility.Roblox;
using Polytoria.Datamodel.Resources;
using Polytoria.Enums;
using Polytoria.Scripting.Datatypes;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class UIScrollView : UIContainer
{
	private readonly StyleBoxFlat _robloxStyle = new();
	private Panel? _robloxBackgroundPanel;
	private Color _robloxBackgroundColor = Colors.White;
	private Color _robloxBorderColor = Colors.Black;
	private float _robloxBorderWidth;
	private readonly Dictionary<string, (ImageAsset Asset, Action<Resource> Handler)> _robloxScrollbarAssets = new(StringComparer.Ordinal);
	private string _robloxTopImage = "";
	private string _robloxMidImage = "";
	private string _robloxBottomImage = "";

	[Editable, ScriptLegacyProperty("BackgroundColor3")]
	public Color RobloxBackgroundColor3
	{
		get => new(_robloxBackgroundColor.R, _robloxBackgroundColor.G, _robloxBackgroundColor.B, 1);
		set { _robloxBackgroundColor = new(value.R, value.G, value.B, _robloxBackgroundColor.A); ApplyRobloxFrameStyle(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("BackgroundTransparency")]
	public float RobloxBackgroundTransparency
	{
		get => 1 - _robloxBackgroundColor.A;
		set { if (!float.IsFinite(value)) return; _robloxBackgroundColor.A = 1 - Mathf.Clamp(value, 0, 1); ApplyRobloxFrameStyle(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("BorderColor3")]
	public Color RobloxBorderColor3 { get => _robloxBorderColor; set { _robloxBorderColor = value; ApplyRobloxFrameStyle(); OnPropertyChanged(); } }
	[Editable, ScriptLegacyProperty("BorderSizePixel")]
	public float RobloxBorderSizePixel { get => _robloxBorderWidth; set { if (!float.IsFinite(value)) return; _robloxBorderWidth = Math.Max(0, value); ApplyRobloxFrameStyle(); OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("TopImage")]
	public string RobloxTopImage { get => _robloxTopImage; set { string next = value ?? ""; if (_robloxTopImage == next) return; _robloxTopImage = next; LoadRobloxScrollbarImage("top", _robloxTopImage); } }
	[Editable, ScriptLegacyProperty("MidImage")]
	public string RobloxMidImage { get => _robloxMidImage; set { string next = value ?? ""; if (_robloxMidImage == next) return; _robloxMidImage = next; LoadRobloxScrollbarImage("middle", _robloxMidImage); } }
	[Editable, ScriptLegacyProperty("BottomImage")]
	public string RobloxBottomImage { get => _robloxBottomImage; set { string next = value ?? ""; if (_robloxBottomImage == next) return; _robloxBottomImage = next; LoadRobloxScrollbarImage("bottom", _robloxBottomImage); } }
	private RobloxScriptUDim2 _robloxCanvasSize = RobloxScriptUDim2.New(0, 0, 0, 0);
	private bool _robloxScrollingEnabled = true;

	[ScriptLegacyProperty("CanvasPosition")]
	public PTVector2 RobloxCanvasPosition
	{
		get => PTVector2.FromGDClass(RobloxCanvasPositionNative);
		set => RobloxCanvasPositionNative = new(value.X, value.Y);
	}
	[Editable]
	public Vector2 RobloxCanvasPositionNative
	{
		get => new(_scrollContainer?.ScrollHorizontal ?? 0, _scrollContainer?.ScrollVertical ?? 0);
		set { if (_scrollContainer != null) { _scrollContainer.ScrollHorizontal = ToFiniteOffset(value.X); _scrollContainer.ScrollVertical = ToFiniteOffset(value.Y); } }
	}

	[ScriptLegacyProperty("CanvasSize")]
	public RobloxScriptUDim2 RobloxCanvasSize
	{
		get => _robloxCanvasSize;
		set
		{
			_robloxCanvasSize = RobloxScriptUDim2.New(
				float.IsFinite(value.X.Scale) ? value.X.Scale : _robloxCanvasSize.X.Scale,
				ToFiniteOffset(value.X.Offset),
				float.IsFinite(value.Y.Scale) ? value.Y.Scale : _robloxCanvasSize.Y.Scale,
				ToFiniteOffset(value.Y.Offset));
			ApplyRobloxCanvasSize();
		}
	}
	[Editable] public Vector2 RobloxCanvasSizeRelative
	{
		get => new(_robloxCanvasSize.X.Scale, _robloxCanvasSize.Y.Scale);
		set { _robloxCanvasSize = RobloxScriptUDim2.New(float.IsFinite(value.X) ? value.X : _robloxCanvasSize.X.Scale, _robloxCanvasSize.X.Offset, float.IsFinite(value.Y) ? value.Y : _robloxCanvasSize.Y.Scale, _robloxCanvasSize.Y.Offset); ApplyRobloxCanvasSize(); }
	}
	[Editable] public Vector2 RobloxCanvasSizeOffset
	{
		get => new(_robloxCanvasSize.X.Offset, _robloxCanvasSize.Y.Offset);
		set { _robloxCanvasSize = RobloxScriptUDim2.New(_robloxCanvasSize.X.Scale, ToFiniteOffset(value.X), _robloxCanvasSize.Y.Scale, ToFiniteOffset(value.Y)); ApplyRobloxCanvasSize(); }
	}

	private int _robloxScrollBarThickness = 12;
	[Editable, ScriptLegacyProperty("ScrollBarThickness")]
	public int RobloxScrollBarThickness
	{
		get => _robloxScrollBarThickness;
		set { _robloxScrollBarThickness = System.Math.Max(0, value); ApplyRobloxScrollBarThickness(); OnPropertyChanged(); }
	}

	[Editable, ScriptLegacyProperty("ScrollingEnabled")]
	public bool RobloxScrollingEnabled
	{
		get => _robloxScrollingEnabled;
		set { _robloxScrollingEnabled = value; ApplyScrollModes(); OnPropertyChanged(); }
	}

	private void ApplyRobloxCanvasSize()
	{
		if (_scrollContainer == null) return;
		Control? child = _scrollContainer.GetChildren().OfType<Control>().FirstOrDefault();
		if (child != null)
		{
			float width = (float)(_scrollContainer.Size.X * _robloxCanvasSize.X.Scale + _robloxCanvasSize.X.Offset);
			float height = (float)(_scrollContainer.Size.Y * _robloxCanvasSize.Y.Scale + _robloxCanvasSize.Y.Offset);
			child.CustomMinimumSize = new(
				float.IsFinite(width) ? Mathf.Max(0, width) : 0,
				float.IsFinite(height) ? Mathf.Max(0, height) : 0);
		}
	}

	private static int ToFiniteOffset(float value)
	{
		if (!float.IsFinite(value)) return 0;
		if (value <= int.MinValue) return int.MinValue;
		if (value >= int.MaxValue) return int.MaxValue;
		return (int)value;
	}

	private void ApplyRobloxScrollBarThickness()
	{
		if (_scrollContainer == null) return;
		ScrollBar? vertical = _scrollContainer.GetVScrollBar();
		ScrollBar? horizontal = _scrollContainer.GetHScrollBar();
		if (vertical != null) vertical.CustomMinimumSize = new(_robloxScrollBarThickness, 0);
		if (horizontal != null) horizontal.CustomMinimumSize = new(0, _robloxScrollBarThickness);
		ApplyScrollModes();
	}
	private TouchScrollContainer _scrollContainer = null!;
	private ScrollModeEnum _horizontalScrollMode = ScrollModeEnum.Auto;
	private ScrollModeEnum _verticalScrollMode = ScrollModeEnum.Auto;

	private void ApplyScrollModes()
	{
		if (_scrollContainer == null) return;
		_scrollContainer.HorizontalScrollMode = NativeScrollMode(_horizontalScrollMode);
		_scrollContainer.VerticalScrollMode = NativeScrollMode(_verticalScrollMode);
	}

	private ScrollContainer.ScrollMode NativeScrollMode(ScrollModeEnum mode)
	{
		if (!_robloxScrollingEnabled || mode == ScrollModeEnum.Disabled) return ScrollContainer.ScrollMode.Disabled;
		if (_robloxScrollBarThickness == 0 || mode == ScrollModeEnum.NeverShow) return ScrollContainer.ScrollMode.ShowNever;
		return mode == ScrollModeEnum.AlwaysShow ? ScrollContainer.ScrollMode.ShowAlways : ScrollContainer.ScrollMode.Auto;
	}

	[Editable, ScriptProperty, DefaultValue(ScrollModeEnum.Auto)]
	public ScrollModeEnum HorizontalScrollMode
	{
		get => _horizontalScrollMode;
		set
		{
			_horizontalScrollMode = value;

			ApplyScrollModes();

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(ScrollModeEnum.Auto)]
	public ScrollModeEnum VerticalScrollMode
	{
		get => _verticalScrollMode;
		set
		{
			_verticalScrollMode = value;

			ApplyScrollModes();

			OnPropertyChanged();
		}
	}

	public override Node CreateGDNode()
	{
		return new TouchScrollContainer();
	}

	public override void InitGDNode()
	{
		_scrollContainer = (TouchScrollContainer)GDNode;
		base.InitGDNode();
		_robloxBackgroundPanel = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore, ShowBehindParent = true };
		_robloxBackgroundPanel.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
		_robloxBackgroundPanel.AddThemeStyleboxOverride("panel", _robloxStyle);
		GDNode.AddChild(_robloxBackgroundPanel, false, Node.InternalMode.Back);
		ApplyRobloxFrameStyle();
		_scrollContainer.Resized += ApplyRobloxCanvasSize;
		_scrollContainer.ChildEnteredTree += _ => Callable.From(ApplyRobloxCanvasSize).CallDeferred();
		ApplyRobloxScrollBarThickness();
	}

	public override void PreDelete()
	{
		foreach ((ImageAsset asset, Action<Resource> handler) in _robloxScrollbarAssets.Values)
		{
			asset.ResourceLoaded -= handler;
			asset.UnlinkFrom(this);
		}
		_robloxScrollbarAssets.Clear();
		base.PreDelete();
	}

	private void ApplyRobloxFrameStyle()
	{
		_robloxStyle.BgColor = _robloxBackgroundColor;
		_robloxStyle.BorderColor = _robloxBorderColor;
		int width = Mathf.RoundToInt(_robloxBorderWidth);
		_robloxStyle.BorderWidthTop = width;
		_robloxStyle.BorderWidthBottom = width;
		_robloxStyle.BorderWidthLeft = width;
		_robloxStyle.BorderWidthRight = width;
	}

	private void LoadRobloxScrollbarImage(string slot, string source)
	{
		if (_robloxScrollbarAssets.Remove(slot, out var previous))
		{
			previous.Asset.ResourceLoaded -= previous.Handler;
			previous.Asset.UnlinkFrom(this);
		}
		long? assetId = RobloxNodeAdapter.ExtractAssetId(source);
		if (!assetId.HasValue && long.TryParse(source, out long numeric)) assetId = numeric;
		if (assetId is not > 0) return;
		RobloxImageAsset image = New<RobloxImageAsset>();
		image.RobloxAssetID = assetId.Value;
		image.LinkTo(this);
		Action<Resource> handler = resource => ApplyRobloxScrollbarImage(slot, resource as Texture2D);
		image.ResourceLoaded += handler;
		_robloxScrollbarAssets[slot] = (image, handler);
		if (image.IsResourceLoaded && image.Resource != null) ApplyRobloxScrollbarImage(slot, image.Resource as Texture2D);
		else image.QueueLoadResource();
	}

	private void ApplyRobloxScrollbarImage(string slot, Texture2D? texture)
	{
		if (texture == null || _scrollContainer == null) return;
		ScrollBar? vertical = _scrollContainer.GetVScrollBar();
		ScrollBar? horizontal = _scrollContainer.GetHScrollBar();
		string themeName = slot switch { "top" => "decrement", "bottom" => "increment", _ => "grabber" };
		vertical?.AddThemeIconOverride(themeName, texture);
		horizontal?.AddThemeIconOverride(themeName, texture);
	}

	public override void Init()
	{
		base.Init();

		ClipDescendants = true;
		Callable.From(ApplyRobloxCanvasSize).CallDeferred();

		// Scroll to start at the last frame
		Callable.From(() =>
		{
			Callable.From(() =>
			{
				_scrollContainer.ScrollHorizontal = 0;
				_scrollContainer.ScrollVertical = 0;
			}).CallDeferred();
		}).CallDeferred();
	}

	[ScriptEnum("UIScrollMode")]
	public enum ScrollModeEnum
	{
		Disabled,
		Auto,
		AlwaysShow,
		NeverShow
	}
}
