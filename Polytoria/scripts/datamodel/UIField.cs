// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using System;
using System.Collections.Generic;
using Polytoria.Attributes;
#if CREATOR
using Polytoria.Datamodel.Creator;
#endif
using Polytoria.Scripting;
using Polytoria.Shared;
using Polytoria.Compatibility.Roblox;
using Polytoria.Scripting.Datatypes;
using Polytoria.Datamodel.Services;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class UIField : Instance
{
	private bool HasLiveControl => !IsDeleted && GodotObject.IsInstanceValid(NodeControl) && !NodeControl.IsQueuedForDeletion();
	// FontAsset is a native resource handle, not a portable Roblox font token.
	// Preserve the authored selection explicitly through save/clone/snapshot.
	private string _robloxFont = "Arial", _robloxFontFace = "";
	[Editable]
	public string RobloxFont { get => _robloxFont; set { _robloxFont = value; OnPropertyChanged(); } }
	[Editable]
	public string RobloxFontFace { get => _robloxFontFace; set { _robloxFontFace = value; OnPropertyChanged(); } }
	[ScriptLegacyProperty("Position")]
	public RobloxScriptUDim2 RobloxPosition
	{
		get => RobloxScriptUDim2.New(PositionRelative.X, (int)PositionOffset.X, PositionRelative.Y, (int)PositionOffset.Y);
		set { PositionRelative = new(value.X.Scale, value.Y.Scale); PositionOffset = new(value.X.Offset, value.Y.Offset); }
	}

	[ScriptLegacyProperty("Size")]
	public RobloxScriptUDim2 RobloxSize
	{
		get => RobloxScriptUDim2.New(SizeRelative.X, (int)SizeOffset.X, SizeRelative.Y, (int)SizeOffset.Y);
		set { SizeRelative = new(value.X.Scale, value.Y.Scale); SizeOffset = new(value.X.Offset, value.Y.Offset); }
	}

	[ScriptLegacyProperty("AnchorPoint")]
	public PTVector2 RobloxAnchorPoint { get => PTVector2.FromGDClass(PivotPoint); set => PivotPoint = new(value.X, value.Y); }

	private int _robloxGuiStyle;
	[Editable]
	public int RobloxGuiStyle { get => _robloxGuiStyle; set { _robloxGuiStyle = value; OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("Active")]
	public bool RobloxActive { get => _robloxActive; set { _robloxActive = value; OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("ClipsDescendants")]
	public bool RobloxClipsDescendants { get => ClipDescendants; set => ClipDescendants = value; }

	[ScriptLegacyProperty("AbsolutePosition")]
	public PTVector2 RobloxAbsolutePosition => PTVector2.FromGDClass(AbsolutePosition);

	[ScriptLegacyProperty("AbsoluteSize")]
	public PTVector2 RobloxAbsoluteSize => PTVector2.FromGDClass(AbsoluteSize);

	internal Control NodeControl = null!;
	internal StyleBoxFlat _styleBox = new()
	{
		AntiAliasing = true,
		AntiAliasingSize = 1,
		CornerDetail = 20,
	};
	private Panel? _bgPanel;
	private bool _robloxActive = true;
	private Vector2 _positionOffset = new(0, 0);
	private Vector2 _positionRelative = new(0.5f, 0.5f);
	private Vector2 _sizeOffset = new(100, 100);
	private Vector2 _sizeRelative = new(0, 0);
	private Vector2 _pivotPoint = new(0.5f, 0.5f);
	private Vector2 _scale = new(1f, 1f);
	private float _rotation = 0;
	private bool _clipDescendants = false;
	private bool _queuedRecomputeTransform = false;
	private static bool _recomputingTransforms;
	private ulong _lastRecomputeFrame = ulong.MaxValue;
	private MaskModeEnum _maskModeEnum = MaskModeEnum.Disabled;
	private bool _ignoreMouse = false;
	private int _zIndex = 0;
	private bool _robloxDraggable;
	private bool _robloxDragging;
	private Vector2 _robloxDragPointerStart;
	private Vector2 _robloxDragOffsetStart;
	private Tween? _robloxPositionTween;
	private Tween? _robloxSizeTween;

	[Editable, ScriptLegacyProperty("Draggable")]
	public bool RobloxDraggable
	{
		get => _robloxDraggable;
		set { _robloxDraggable = value; if (!value) _robloxDragging = false; OnPropertyChanged(); }
	}

	internal bool OverrideAbsSize;
	internal Vector2 OverrideAbsSizeTo;
	internal bool OverrideParentCheck = false;

	private bool _visible = true;
	[Editable, ScriptProperty]
	public Vector2 PositionOffset
	{
		get => _positionOffset;
		set
		{
			_positionOffset = value;
			QueueRecomputeTransform();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Vector2 PositionRelative
	{
		get => _positionRelative;
		set
		{
			_positionRelative = value;
			QueueRecomputeTransform();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float Rotation
	{
		get => _rotation;
		set
		{
			_rotation = value;
			QueueRecomputeTransform();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Vector2 SizeOffset
	{
		get => _sizeOffset;
		set
		{
			_sizeOffset = value;
			QueueRecomputeTransform();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Vector2 SizeRelative
	{
		get => _sizeRelative;
		set
		{
			_sizeRelative = value;
			QueueRecomputeTransform();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool ClipDescendants
	{
		get => _clipDescendants;
		set
		{
			_clipDescendants = value;
			NodeControl.ClipContents = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Vector2 PivotPoint
	{
		get => _pivotPoint;
		set
		{
			_pivotPoint = value;
			QueueRecomputeTransform();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Vector2 Scale
	{
		get => _scale;
		set
		{
			_scale = value;
			NodeControl.Scale = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool Visible
	{
		get => _visible;
		set
		{
			_visible = value;
			RecomputeVisible();
			OnInteractionStateChanged();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public MaskModeEnum MaskMode
	{
		get => _maskModeEnum;
		set
		{
			_maskModeEnum = value;
			NodeControl.ClipChildren = value switch
			{
				MaskModeEnum.Disabled => Control.ClipChildrenMode.Disabled,
				MaskModeEnum.ClipOnly => Control.ClipChildrenMode.Only,
				MaskModeEnum.ClipAndDraw => Control.ClipChildrenMode.AndDraw,
				_ => Control.ClipChildrenMode.Disabled,
			};
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool IgnoreMouse
	{
		get => _ignoreMouse;
		set
		{
			_ignoreMouse = value;
			OnPropertyChanged();
			NodeControl.MouseFilter = value ? Control.MouseFilterEnum.Ignore : Control.MouseFilterEnum.Stop;
			OnInteractionStateChanged();
		}
	}

	protected virtual void OnInteractionStateChanged() { }

	private int _layoutOrder;

	[Editable, ScriptLegacyProperty("LayoutOrder"), SyncVar(ServerOnly = true)]
	public int LayoutOrder
	{
		get => _layoutOrder;
		set
		{
			if (_layoutOrder == value) return;
			_layoutOrder = value;
			(Parent as UIContainer)?.QueueChildLayoutOrder();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptLegacyProperty("AutoLocalize"), SyncVar(ServerOnly = true)]
	public bool AutoLocalize
	{
		get => NodeControl.AutoTranslateMode != Node.AutoTranslateModeEnum.Disabled;
		set
		{
			NodeControl.AutoTranslateMode = value ? Node.AutoTranslateModeEnum.Inherit : Node.AutoTranslateModeEnum.Disabled;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public int ZIndex
	{
		get => _zIndex;
		set
		{
			_zIndex = value;
			NodeControl.ZIndex = value;
			FindSurfaceGuiAncestor()?.QueueRobloxZOrder();
			OnPropertyChanged();
		}
	}

	private GUI3D? FindSurfaceGuiAncestor()
	{
		for (Instance? current = Parent; current != null; current = current.Parent)
			if (current is GUI3D { RobloxSourceClass: "SurfaceGui" } surface) return surface;
		return null;
	}

	[ScriptProperty] public Vector2 AbsolutePosition => NodeControl.GlobalPosition;
	[ScriptProperty] public Vector2 AbsoluteSize => OverrideAbsSize ? OverrideAbsSizeTo : NodeControl.Size;

	[ScriptProperty] public PTSignal MouseEnter { get; private set; } = new();
	[ScriptProperty] public PTSignal MouseExit { get; private set; } = new();

	[ScriptProperty] public PTSignal MouseDown { get; private set; } = new();
	[ScriptProperty] public PTSignal MouseUp { get; private set; } = new();
	[ScriptLegacyProperty("InputBegan")] public PTSignal<RobloxInputObject> RobloxInputBegan { get; private set; } = new();
	[ScriptLegacyProperty("InputChanged")] public PTSignal<RobloxInputObject> RobloxInputChanged { get; private set; } = new();
	[ScriptLegacyProperty("InputEnded")] public PTSignal<RobloxInputObject> RobloxInputEnded { get; private set; } = new();
	[ScriptLegacyProperty("MouseLeave")] public PTSignal RobloxMouseLeave => MouseExit;
	[ScriptLegacyProperty("MouseButton1Down")] public PTSignal RobloxMouseButton1Down => MouseDown;
	[ScriptLegacyProperty("MouseButton1Up")] public PTSignal RobloxMouseButton1Up => MouseUp;
	[ScriptProperty] public PTSignal TransformChanged { get; private set; } = new();
	[ScriptProperty] public PTSignal VisibilityChanged { get; private set; } = new();

	[ScriptProperty] public bool IsVisibleInTree => NodeControl.IsVisibleInTree();

	/// <summary>Animates Roblox UDim2 layout using the legacy GuiObject API.</summary>
	[ScriptLegacyMethod("TweenPosition", ConvertParamsToGD = false)]
	public bool RobloxTweenPosition(RobloxScriptUDim2 position,
		object? easingDirection = null, object? easingStyle = null,
		float time = 1, bool @override = false, PTCallback? callback = null) =>
		StartRobloxGuiTween(position, null, ResolveLegacyGuiTweenEnum(easingDirection, "EasingDirection", "Out"),
			ResolveLegacyGuiTweenEnum(easingStyle, "EasingStyle", "Quad"), time, @override, callback);

	/// <summary>Animates Roblox UDim2 layout using the legacy GuiObject API.</summary>
	[ScriptLegacyMethod("TweenSize", ConvertParamsToGD = false)]
	public bool RobloxTweenSize(RobloxScriptUDim2 size,
		object? easingDirection = null, object? easingStyle = null,
		float time = 1, bool @override = false, PTCallback? callback = null) =>
		StartRobloxGuiTween(null, size, ResolveLegacyGuiTweenEnum(easingDirection, "EasingDirection", "Out"),
			ResolveLegacyGuiTweenEnum(easingStyle, "EasingStyle", "Quad"), time, @override, callback);

	/// <summary>Animates Roblox position and size together with one completion callback.</summary>
	[ScriptLegacyMethod("TweenSizeAndPosition", ConvertParamsToGD = false)]
	public bool RobloxTweenSizeAndPosition(RobloxScriptUDim2 size, RobloxScriptUDim2 position,
		object? easingDirection = null, object? easingStyle = null,
		float time = 1, bool @override = false, PTCallback? callback = null) =>
		StartRobloxGuiTween(position, size, ResolveLegacyGuiTweenEnum(easingDirection, "EasingDirection", "Out"),
			ResolveLegacyGuiTweenEnum(easingStyle, "EasingStyle", "Quad"), time, @override, callback);

	internal static RobloxEnumItem ResolveLegacyGuiTweenEnum(object? value, string category, string defaultName)
	{
		if (value == null) value = defaultName;
		if (value is RobloxEnumItem enumItem)
		{
			if (!string.Equals(enumItem.EnumType, category, StringComparison.Ordinal))
				throw new ArgumentException($"GUI tween easing value must be an Enum.{category} item or its legacy name.", nameof(value));
			return enumItem;
		}
		if (value is not string name)
			throw new ArgumentException($"GUI tween easing value must be an Enum.{category} item or its legacy name.", nameof(value));
		bool valid = category switch
		{
			"EasingDirection" => name is "In" or "Out" or "InOut",
			"EasingStyle" => name is "Linear" or "Sine" or "Quad" or "Cubic" or "Quart" or "Quint"
				or "Exponential" or "Circular" or "Elastic" or "Back" or "Bounce",
			_ => false,
		};
		if (!valid) throw new ArgumentException($"Unsupported GUI tween {category} '{name}'.", nameof(value));
		return new RobloxEnumItem(category, name, 0);
	}

	private bool StartRobloxGuiTween(RobloxScriptUDim2? position, RobloxScriptUDim2? size,
		RobloxEnumItem? easingDirection, RobloxEnumItem? easingStyle, float time, bool @override, PTCallback? callback)
	{
		ArgumentNullException.ThrowIfNull(position ?? size);
		if (NodeControl == null) return false;
		RobloxEnumItem directionItem = easingDirection ?? new("EasingDirection", "Out", 1);
		RobloxEnumItem styleItem = easingStyle ?? new("EasingStyle", "Quad", 3);
		TweenService.TweenDirectionEnum direction = TweenService.ResolveDirection(directionItem);
		TweenService.TweenTransitionEnum transition = TweenService.ResolveTransition(styleItem);
		if (!float.IsFinite(time) || time < 0) throw new ArgumentOutOfRangeException(nameof(time), "Tween time must be finite and non-negative");

		bool movesPosition = position != null;
		bool resizes = size != null;
		Tween? positionTween = movesPosition ? _robloxPositionTween : null;
		Tween? sizeTween = resizes ? _robloxSizeTween : null;
		if (!@override && ((positionTween?.IsRunning() ?? false) || (sizeTween?.IsRunning() ?? false))) return false;
		if (@override)
		{
			if (positionTween?.IsRunning() == true) positionTween.Kill();
			if (sizeTween?.IsRunning() == true && !ReferenceEquals(sizeTween, positionTween)) sizeTween.Kill();
		}

		RobloxScriptUDim2? fromPosition = movesPosition ? RobloxPosition : null;
		RobloxScriptUDim2? fromSize = resizes ? RobloxSize : null;
		RobloxScriptUDim2? targetPosition = position == null ? null : Copy(position);
		RobloxScriptUDim2? targetSize = size == null ? null : Copy(size);
		if (time == 0)
		{
			if (targetPosition != null) RobloxPosition = targetPosition;
			if (targetSize != null) RobloxSize = targetSize;
			callback?.Invoke();
			return true;
		}

		Tween tween = NodeControl.CreateTween();
		RobloxTweenInfo info = RobloxTweenInfo.New(time, styleItem, directionItem);
		tween.TweenMethod(Callable.From((float alpha) =>
		{
			float eased = alpha <= 0 ? 0 : alpha >= 1 ? 1 : TweenService.Evaluate(alpha, transition, direction);
			if (fromPosition != null && targetPosition != null) RobloxPosition = Lerp(fromPosition, targetPosition, eased);
			if (fromSize != null && targetSize != null) RobloxSize = Lerp(fromSize, targetSize, eased);
		}), 0f, 1f, info.Time);

		if (movesPosition) _robloxPositionTween = tween;
		if (resizes) _robloxSizeTween = tween;
		tween.Finished += () =>
		{
			if (ReferenceEquals(_robloxPositionTween, tween)) _robloxPositionTween = null;
			if (ReferenceEquals(_robloxSizeTween, tween)) _robloxSizeTween = null;
			callback?.Invoke();
		};
		return true;
	}

	private static RobloxScriptUDim2 Copy(RobloxScriptUDim2 value) => RobloxScriptUDim2.New(
		value.X.Scale, value.X.Offset, value.Y.Scale, value.Y.Offset);

	private static RobloxScriptUDim2 Lerp(RobloxScriptUDim2 from, RobloxScriptUDim2 to, float alpha) => RobloxScriptUDim2.New(
		Mathf.Lerp(from.X.Scale, to.X.Scale, alpha), Mathf.RoundToInt(Mathf.Lerp(from.X.Offset, to.X.Offset, alpha)),
		Mathf.Lerp(from.Y.Scale, to.Y.Scale, alpha), Mathf.RoundToInt(Mathf.Lerp(from.Y.Offset, to.Y.Offset, alpha)));

	internal bool IsParentedToUI = false;
	internal bool IsParentedToCreatorGUI = false;

	private Rect2 _oldRect;
	private bool _oldVisible;

	public override Node CreateGDNode()
	{
		return Globals.LoadNetworkedObjectScene(ClassName)!;
	}

	public override void InitGDNode()
	{
		NodeControl = (Control)GDNode;
		base.InitGDNode();
	}

	public override void EnterTree()
	{
		// Hide if not in GUI related class
		if (Parent is not PlayerGUI and not UIField and not GUI and not GUI3D)
		{
			IsParentedToUI = false;
		}
		else
		{
			IsParentedToUI = true;
		}
#if CREATOR
		IsParentedToCreatorGUI = IsDescendantOfClass<CreatorGUI>();
		if (!IsParentedToCreatorGUI)
		{
			NodeControl.MouseFilter = IgnoreMouse ? Control.MouseFilterEnum.Ignore : Control.MouseFilterEnum.Pass;
			NodeControl.FocusMode = Control.FocusModeEnum.Click;
		}
#endif
		QueueRecomputeTransform();
		RecomputeVisible();
		base.EnterTree();
		(Parent as UIContainer)?.QueueChildLayoutOrder();
		if (FindSurfaceGuiAncestor() is { } surface) surface.QueueRobloxZOrder();
		else
		{
			NodeControl.ZAsRelative = true;
			NodeControl.ZIndex = _zIndex;
		}
	}

	internal ControllerState? _controllerState;

	private const string CornerRadiusPropName = "CornerRadius";

	internal void OnCornerControllerEnter()
	{
		_controllerState ??= new();
		if (_controllerState.CornerCount++ == 0)
		{
			_controllerState.SavedCorners[0] = _styleBox.CornerRadiusTopLeft;
			_controllerState.SavedCorners[1] = _styleBox.CornerRadiusTopRight;
			_controllerState.SavedCorners[2] = _styleBox.CornerRadiusBottomLeft;
			_controllerState.SavedCorners[3] = _styleBox.CornerRadiusBottomRight;
		}
	}

	internal void OnCornerControllerExit()
	{
		if (_controllerState == null) return;
		if (--_controllerState.CornerCount > 0) return;
		_styleBox.CornerRadiusTopLeft = _controllerState.SavedCorners[0];
		_styleBox.CornerRadiusTopRight = _controllerState.SavedCorners[1];
		_styleBox.CornerRadiusBottomLeft = _controllerState.SavedCorners[2];
		_styleBox.CornerRadiusBottomRight = _controllerState.SavedCorners[3];
		SyncCornerPanel();
		OnPropertyChanged(CornerRadiusPropName, syncToNet: false);
	}

	private const string BorderWidthPropName = "BorderWidth";
	private const string BorderColorPropName = "BorderColor";

	internal void OnStrokeControllerEnter()
	{
		_controllerState ??= new();
		if (_controllerState.StrokeCount++ == 0)
		{
			_controllerState.SavedBorderWidths[0] = _styleBox.BorderWidthTop;
			_controllerState.SavedBorderWidths[1] = _styleBox.BorderWidthBottom;
			_controllerState.SavedBorderWidths[2] = _styleBox.BorderWidthLeft;
			_controllerState.SavedBorderWidths[3] = _styleBox.BorderWidthRight;
			_controllerState.SavedBorderColor = _styleBox.BorderColor;
		}
	}

	internal void OnStrokeControllerExit()
	{
		if (_controllerState == null) return;
		if (--_controllerState.StrokeCount > 0) return;
		_styleBox.BorderWidthTop = _controllerState.SavedBorderWidths[0];
		_styleBox.BorderWidthBottom = _controllerState.SavedBorderWidths[1];
		_styleBox.BorderWidthLeft = _controllerState.SavedBorderWidths[2];
		_styleBox.BorderWidthRight = _controllerState.SavedBorderWidths[3];
		_styleBox.BorderColor = _controllerState.SavedBorderColor;
		OnPropertyChanged(BorderWidthPropName, syncToNet: false);
		OnPropertyChanged(BorderColorPropName, syncToNet: false);
	}

	internal int CornerControllerCount => _controllerState?.CornerCount ?? 0;
	internal int StrokeControllerCount => _controllerState?.StrokeCount ?? 0;

	internal int[] SavedCorners
	{
		get { _controllerState ??= new(); return _controllerState.SavedCorners; }
	}

	internal int[] SavedBorderWidths
	{
		get { _controllerState ??= new(); return _controllerState.SavedBorderWidths; }
	}

	internal Color SavedBorderColor
	{
		get => _controllerState?.SavedBorderColor ?? default;
		set { _controllerState ??= new(); _controllerState.SavedBorderColor = value; }
	}

	internal void InternalSetRotation(float degrees)
	{
		_rotation = degrees;
		NodeControl.Rotation = Mathf.DegToRad(degrees);
	}

	internal (float TopLeft, float TopRight, float BottomLeft, float BottomRight) InternalGetCorners()
		=> (_styleBox.CornerRadiusTopLeft, _styleBox.CornerRadiusTopRight,
			_styleBox.CornerRadiusBottomLeft, _styleBox.CornerRadiusBottomRight);

	internal void InternalSetAllCorners(float tl, float tr, float bl, float br)
	{
		_styleBox.CornerRadiusTopLeft = Mathf.RoundToInt(tl);
		_styleBox.CornerRadiusTopRight = Mathf.RoundToInt(tr);
		_styleBox.CornerRadiusBottomLeft = Mathf.RoundToInt(bl);
		_styleBox.CornerRadiusBottomRight = Mathf.RoundToInt(br);
		SyncCornerPanel();
		OnPropertyChanged(CornerRadiusPropName, syncToNet: false);
	}

	internal void InternalSetStroke(int width, Color color)
	{
		_styleBox.BorderWidthTop = width;
		_styleBox.BorderWidthBottom = width;
		_styleBox.BorderWidthLeft = width;
		_styleBox.BorderWidthRight = width;
		_styleBox.BorderColor = color;
		OnPropertyChanged(BorderWidthPropName, syncToNet: false);
		OnPropertyChanged(BorderColorPropName, syncToNet: false);
	}

	internal static Panel CreateOverlayPanel()
	{
		return new Panel
		{
			MouseFilter = Control.MouseFilterEnum.Ignore,
			ShowBehindParent = true,
			AnchorLeft = 0,
			AnchorRight = 1,
			AnchorTop = 0,
			AnchorBottom = 1,
		};
	}

	private void SyncCornerPanel()
	{
		if (NodeControl == null) return;
		if (NodeControl is Panel or TextureRect) return;

		bool hasCorners = _styleBox.CornerRadiusTopLeft > 0
			|| _styleBox.CornerRadiusTopRight > 0
			|| _styleBox.CornerRadiusBottomLeft > 0
			|| _styleBox.CornerRadiusBottomRight > 0;

		if (hasCorners && _bgPanel == null)
		{
			_bgPanel = CreateOverlayPanel();
			_bgPanel.AddThemeStyleboxOverride("panel", _styleBox);
			NodeControl.AddChild(_bgPanel);
			NodeControl.MoveChild(_bgPanel, 0);
		}
		else if (!hasCorners && _bgPanel != null)
		{
			_bgPanel.QueueFree();
			_bgPanel = null;
		}
	}

	public override void Init()
	{
		if (NodeControl is Panel)
			NodeControl.AddThemeStyleboxOverride("panel", _styleBox);

		NodeControl.MouseEntered += OnMouseEntered;
		NodeControl.MouseExited += OnMouseExited;
		NodeControl.GuiInput += GuiInput;

		NodeControl.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
		NodeControl.SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter;

		IgnoreMouse = false;

		base.Init();
		SetProcess(true);
	}

	public override void PreDelete()
	{
		if (GodotObject.IsInstanceValid(_bgPanel)) _bgPanel!.QueueFree();
		_bgPanel = null;
		if (GodotObject.IsInstanceValid(NodeControl))
		{
			NodeControl.MouseEntered -= OnMouseEntered;
			NodeControl.MouseExited -= OnMouseExited;
			NodeControl.GuiInput -= GuiInput;
		}
		base.PreDelete();
	}

	public override void Ready()
	{
		Callable.From(() =>
		{
			QueueRecomputeTransform();
			RecomputeVisible();
		}).CallDeferred();
		base.Ready();
	}

	public override void Process(double delta)
	{
		if (!HasLiveControl)
		{
			_queuedRecomputeTransform = false;
			SetProcess(false);
			return;
		}
		if (_queuedRecomputeTransform)
		{
			// Child-first process snapshots still drain the highest dirty ancestor
			// once. Its pass clears descendant requests before their later slots.
			UIField root = this;
			for (Instance? parent = Parent; parent is UIField field; parent = field.Parent)
				if (field._queuedRecomputeTransform) root = field;
			// Requests raised by this pass wait for the next frame, even when
			// another dirty descendant remains in Globals' process snapshot.
			if (root._lastRecomputeFrame != Engine.GetProcessFrames()) root.RecomputeTransform();
		}
		base.Process(delta);
	}

	private void GuiInput(InputEvent @event)
	{
		var input = MakeGuiInputObject(@event);
		if (input != null)
		{
			if (IsMouseWheelInput(@event) || @event is InputEventMouseMotion or InputEventScreenDrag or InputEventJoypadMotion)
				RobloxInputChanged.Invoke(input);
			else if (@event is InputEventKey { Pressed: true } or InputEventMouseButton { Pressed: true } or InputEventScreenTouch { Pressed: true } or InputEventJoypadButton { Pressed: true })
				RobloxInputBegan.Invoke(input);
			else
				RobloxInputEnded.Invoke(input);
		}
		if (_robloxDragging && @event is InputEventMouseMotion)
		{
			PositionOffset = _robloxDragOffsetStart + NodeControl.GetGlobalMousePosition() - _robloxDragPointerStart;
			NodeControl.AcceptEvent();
			return;
		}
		if (@event is InputEventMouseButton btn && btn.ButtonIndex == MouseButton.Left)
		{
			if (btn.Pressed)
			{
				MouseDown.Invoke();
				if (RobloxDraggable)
				{
					_robloxDragging = true;
					_robloxDragPointerStart = NodeControl.GetGlobalMousePosition();
					_robloxDragOffsetStart = PositionOffset;
					NodeControl.AcceptEvent();
				}
#if CREATOR
				if (!IsParentedToCreatorGUI)
				{
					if (!IsMouseOverChildUIField())
					{
						if (Root.CreatorContext?.Selections.HasSelected(this) != true)
						{
							Root.CreatorContext?.Selections.SelectOnly(this);
						}
						NodeControl.AcceptEvent();
					}
				}
#endif
			}
			else
			{
				_robloxDragging = false;
				MouseUp.Invoke();
			}
		}

		if (@event is InputEventScreenTouch touch)
		{
			if (touch.Pressed)
			{
				MouseDown.Invoke();
			}
			else
			{
				MouseUp.Invoke();
			}

			NodeControl.AcceptEvent();
			return;
		}
	}

	private RobloxInputObject? MakeGuiInputObject(InputEvent input)
	{
		string inputType = input switch
		{
			InputEventKey => "Keyboard",
			InputEventMouseMotion => "MouseMovement",
			InputEventMouseButton { ButtonIndex: MouseButton.Left } => "MouseButton1",
			InputEventMouseButton { ButtonIndex: MouseButton.Right } => "MouseButton2",
			InputEventMouseButton { ButtonIndex: MouseButton.Middle } => "MouseButton3",
			InputEventMouseButton => "MouseWheel",
			InputEventScreenTouch or InputEventScreenDrag => "Touch",
			InputEventJoypadButton or InputEventJoypadMotion => "Gamepad1",
			_ => "None",
		};
		string state = input switch
		{
			InputEventMouseButton { ButtonIndex: MouseButton.WheelUp or MouseButton.WheelDown } => "Change",
			InputEventMouseMotion or InputEventScreenDrag or InputEventJoypadMotion => "Change",
			InputEventKey { Pressed: true } or InputEventMouseButton { Pressed: true } or InputEventScreenTouch { Pressed: true } or InputEventJoypadButton { Pressed: true } => "Begin",
			InputEventKey or InputEventMouseButton or InputEventScreenTouch or InputEventJoypadButton => "End",
			_ => "None",
		};
		if (state == "None") return null;
		Vector2 position = input switch
		{
			InputEventMouse mouse => mouse.GlobalPosition,
			InputEventScreenTouch touch => touch.Position,
			InputEventScreenDrag drag => drag.Position,
			_ => NodeControl.GetGlobalMousePosition(),
		};
		Vector2 delta = input switch
		{
			InputEventMouseMotion motion => motion.Relative,
			InputEventScreenDrag drag => drag.Relative,
			_ => Vector2.Zero,
		};
		float wheelDirection = input is InputEventMouseButton { ButtonIndex: MouseButton.WheelUp } ? 1
			: input is InputEventMouseButton { ButtonIndex: MouseButton.WheelDown } ? -1
			: 0;
		string keyCode = input switch
		{
			InputEventKey key => RobloxEnumLibrary.NormalizeKeyCodeName(
				(key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode).ToString()),
			InputEventMouseButton => "Unknown",
			InputEventJoypadButton or InputEventJoypadMotion => RobloxEnumLibrary.RobloxKeyCodeName(input),
			_ => "Unknown",
		};
		return new RobloxInputObject
		{
			UserInputType = RobloxEnumLibrary.CreateItem("UserInputType", inputType),
			UserInputState = RobloxEnumLibrary.CreateItem("UserInputState", state),
			KeyCode = RobloxEnumLibrary.CreateItem("KeyCode", keyCode),
			Position = PTVector3.FromGDClass(new Vector3(position.X, position.Y, wheelDirection)),
			Delta = PTVector3.FromGDClass(new Vector3(delta.X, delta.Y, 0)),
		};
	}

	private static bool IsMouseWheelInput(InputEvent input) =>
		input is InputEventMouseButton { ButtonIndex: MouseButton.WheelUp or MouseButton.WheelDown };

	private bool IsMouseOverChildUIField()
	{
		if (NodeControl == null) return false;
		Vector2 mousePos = NodeControl.GetGlobalMousePosition();
		foreach (Instance child in GetChildren())
		{
			if (child is UIField { IsHidden: false } uiChild)
			{
				if (uiChild.NodeControl.GetGlobalRect().HasPoint(mousePos))
					return true;
			}
		}
		return false;
	}

	internal void QueueRecomputeTransform()
	{
		if (IsDeleted) return;
		_queuedRecomputeTransform = true;
		SetProcess(true);
	}

	private void OnMouseEntered()
	{
		MouseEnter.Invoke();
	}
	private void OnMouseExited()
	{
		if (NodeControl.HasFocus())
		{
			NodeControl.ReleaseFocus();
		}
		MouseExit.Invoke();
	}

	internal void RecomputeTransform()
	{
		if (_recomputingTransforms)
		{
			// Transform listeners may change geometry or reparent nodes. Do not
			// recursively restart layout from inside the current notification.
			QueueRecomputeTransform();
			return;
		}
		var pending = new Stack<(UIField Field, Instance? Parent)>();
		var visited = new HashSet<UIField>(ReferenceEqualityComparer.Instance);
		var measured = new List<(UIField Field, Instance? Parent, Vector2 Size, Vector2 ParentSize, Vector2 Origin)>();
		pending.Push((this, Parent));
		_recomputingTransforms = true;
		try
		{
			while (pending.TryPop(out var next))
			{
				UIField field = next.Field;
				if (!ReferenceEquals(field.Parent, next.Parent) || !field.HasLiveControl || !visited.Add(field)) continue;
				// Clear before writes/callbacks: a new request for an already visited
				// node belongs to the next frame and must survive this pass.
				field._queuedRecomputeTransform = false;
				field._lastRecomputeFrame = Engine.GetProcessFrames();
				field.SetProcess(false);
				if (!field.MeasureTransform(out Vector2 size, out Vector2 parentSize, out Vector2 origin)) continue;
				if (!ReferenceEquals(field.Parent, next.Parent))
				{
					field.QueueRecomputeTransform();
					continue;
				}
				measured.Add((field, next.Parent, size, parentSize, origin));
				Instance[] children = field.GetChildren();
				for (int index = children.Length - 1; index >= 0; index--)
					if (children[index] is UIField child) pending.Push((child, field));
			}
			// Native Containers derive their minimum from descendants. Arrange
			// after every authored minimum is known, from children to parents,
			// so shrinking a nested container cannot retain its old larger size.
			for (int index = measured.Count - 1; index >= 0; index--)
			{
				var entry = measured[index];
				if (entry.Field.HasLiveControl && ReferenceEquals(entry.Field.Parent, entry.Parent))
					entry.Field.ArrangeTransform(entry.Size, entry.ParentSize, entry.Origin);
			}
			// Publish each final geometry once, after the whole pass is arranged.
			foreach (var entry in measured)
				if (entry.Field.HasLiveControl && ReferenceEquals(entry.Field.Parent, entry.Parent))
					entry.Field.NotifyTransformChanged();
		}
		finally { _recomputingTransforms = false; }
	}

	private bool MeasureTransform(out Vector2 size, out Vector2 parentSize, out Vector2 parentContentOrigin)
	{
		size = Vector2.Zero;
		parentSize = Vector2.Zero;
		parentContentOrigin = Vector2.Zero;
		if (!HasLiveControl || Parent is { IsDeleted: true }) return false;
		if (Parent is GUI3D canvas && !canvas.HasLiveCanvas) return false;

		if (Parent is UIField field)
		{
			parentSize = field.AbsoluteSize;
		}
		else if (Parent is GUI gui)
		{
			parentSize = gui.AbsoluteSize;
		}
		else if (Parent is GUI3D g3D)
		{
			parentSize = g3D.AbsoluteSize;
		}
		if (Parent is UIField parentField && Parent is not UIContainer
			&& parentField.FindChildByClass("RobloxUIPadding") is RobloxUIPadding padding)
		{
			float left = padding.PaddingLeft.Compute(parentSize.X), right = padding.PaddingRight.Compute(parentSize.X);
			float top = padding.PaddingTop.Compute(parentSize.Y), bottom = padding.PaddingBottom.Compute(parentSize.Y);
			parentContentOrigin = new(left, top);
			parentSize = new(Mathf.Max(0, parentSize.X - left - right), Mathf.Max(0, parentSize.Y - top - bottom));
		}

		size = _sizeOffset + (parentSize * _sizeRelative);


		UIAspectRatioRestraint? aspectRatioConstraint = (UIAspectRatioRestraint?)FindChildByClass("UIAspectRatioRestraint");
		if (aspectRatioConstraint != null)
		{
			Vector2? maxSize;
			switch (aspectRatioConstraint.ScaleType)
			{
				case AspectRatioScaleTypeEnum.FitContainer:
					maxSize = parentSize;
					break;
				case AspectRatioScaleTypeEnum.FitMaxSize:
					maxSize = size;
					break;
				default:
					maxSize = null;
					break;
			}

			if (aspectRatioConstraint.DominantAxis == DominantAxisEnum.Width)
			{
				size.Y = size.X / aspectRatioConstraint.AspectRatio;
			}
			else
			{
				size.X = size.Y / aspectRatioConstraint.AspectRatio;
			}

			if (maxSize != null && (maxSize.Value.X < size.X || maxSize.Value.Y < size.Y))
			{
				Vector2 ratio;
				float subordinateAxis = 1 / aspectRatioConstraint.AspectRatio;
				float dominantAxis = 1;
				float higherAxis = Mathf.Max(dominantAxis, subordinateAxis);
				dominantAxis /= higherAxis;
				subordinateAxis /= higherAxis;

				if (aspectRatioConstraint.DominantAxis == DominantAxisEnum.Width)
				{
					ratio = new Vector2(dominantAxis, subordinateAxis);
				}
				else
				{
					ratio = new Vector2(subordinateAxis, dominantAxis);
				}
				size = ratio * Mathf.Min(maxSize.Value.X, maxSize.Value.Y);
			}
		}
		if (FindChildByClass("RobloxUISizeConstraint") is RobloxUISizeConstraint sizeConstraint)
		{
			Vector2 minimum = sizeConstraint.MinSize.IsFinite() ? new(Mathf.Max(0, sizeConstraint.MinSize.X), Mathf.Max(0, sizeConstraint.MinSize.Y)) : Vector2.Zero;
			Vector2 maximum = sizeConstraint.MaxSize.IsFinite() ? new(Mathf.Max(minimum.X, sizeConstraint.MaxSize.X), Mathf.Max(minimum.Y, sizeConstraint.MaxSize.Y)) : new(100000, 100000);
			size = new(Mathf.Clamp(size.X, minimum.X, maximum.X), Mathf.Clamp(size.Y, minimum.Y, maximum.Y));
		}

		NodeControl.CustomMinimumSize = size;
		if (!HasLiveControl) return false;

		OverrideAbsSizeTo = size;
		OverrideAbsSize = true;
		return true;
	}

	private void ArrangeTransform(Vector2 size, Vector2 parentSize, Vector2 parentContentOrigin)
	{
		NodeControl.Size = size;
		if (!HasLiveControl) return;
		NodeControl.PivotOffsetRatio = new(_pivotPoint.X, _pivotPoint.Y);

		if (Parent is not UIContainer)
		{
			Vector2 selfSize = AbsoluteSize;
			Vector2 computedPos = parentContentOrigin + new Vector2(_positionOffset.X, _positionOffset.Y) + (parentSize * new Vector2(_positionRelative.X, _positionRelative.Y)) - (new Vector2(_pivotPoint.X, _pivotPoint.Y) * selfSize);

			NodeControl.Position = computedPos;
			NodeControl.Rotation = Mathf.DegToRad(_rotation);
		}
	}

	private void NotifyTransformChanged()
	{
		Rect2 curTransform = NodeControl.GetGlobalRect();
		if (_oldRect != curTransform)
		{
			_oldRect = curTransform;
			TransformChanged.Invoke();
		}

		if (!HasLiveControl) return;
		foreach (Instance item in GetChildren())
			if (item is RobloxUIGradient gradient) gradient.Refresh();
	}

	protected void RecomputeChildTransforms()
	{
		foreach (Instance item in GetChildren())
		{
			if (item is UIField uifield)
			{
				uifield.RecomputeTransform();
			}
		}
	}

	internal void RecomputeVisible()
	{
		if (!HasLiveControl) return;
		if (!IsHidden && (IsParentedToUI || OverrideParentCheck))
		{
			NodeControl.Visible = _visible;
		}
		else
		{
			NodeControl.Visible = false;
		}
		if (!NodeControl.Visible && NodeControl.HasFocus())
		{
			NodeControl.ReleaseFocus();
		}

		if (_oldVisible != NodeControl.Visible)
		{
			_oldVisible = NodeControl.Visible;
			VisibilityChanged.Invoke();
		}
	}

	public override void HiddenChanged(bool to)
	{
		RecomputeVisible();
		base.HiddenChanged(to);
	}

	[ScriptEnum("UIMaskMode")]
	public enum MaskModeEnum
	{
		Disabled,
		ClipOnly,
		ClipAndDraw
	}

	internal sealed class ControllerState
	{
		public int CornerCount;
		public int StrokeCount;
		public int[] SavedCorners = new int[4];
		public int[] SavedBorderWidths = new int[4];
		public Color SavedBorderColor;
	}
}
