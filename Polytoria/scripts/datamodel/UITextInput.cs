// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Datamodel.Resources;
using Polytoria.Enums;
using Polytoria.Scripting;
using Polytoria.Utils;
using System;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class UITextInput : UIView
{
	private RobloxEnumItem _robloxFontEnum = RobloxEnumLibrary.CreateItem("Font", "SourceSans");
	[ScriptLegacyProperty("Font")]
	public RobloxEnumItem RobloxLegacyFont
	{
		get => _robloxFontEnum;
		set
		{
			if (value == null || value.EnumType != "Font") throw new ArgumentException("Expected Enum.Font");
			_robloxFontEnum = value;
			RobloxFont = value.Name;
			var (preset, weight, style) = UILabel.ResolveRobloxFont(value.Name);
			_fontPreset = preset;
			FontAsset = new BuiltInFontAsset { FontPreset = preset, FontWeight = weight, FontStyle = style };
		}
	}

	[Editable, ScriptLegacyProperty("TextColor3")]
	public Color RobloxTextColor3
	{
		get => new(TextColor.R, TextColor.G, TextColor.B, 1);
		set => TextColor = new(value.R, value.G, value.B, TextColor.A);
	}
	[Editable, ScriptLegacyProperty("TextTransparency")]
	public float RobloxTextTransparency
	{
		get => 1 - TextColor.A;
		set { if (float.IsFinite(value)) TextColor = new(TextColor.R, TextColor.G, TextColor.B, 1 - Mathf.Clamp(value, 0, 1)); }
	}
	[Editable, ScriptLegacyProperty("TextSize")]
	public float RobloxTextSize { get => FontSize * UILabel.FontScaleConversion; set => FontSize = value / UILabel.FontScaleConversion; }
	[Editable, ScriptLegacyProperty("TextScaled")]
	public bool RobloxTextScaled { get => AutoSize; set => AutoSize = value; }
	[Editable, ScriptLegacyProperty("TextStrokeColor3")]
	public Color RobloxTextStrokeColor3
	{
		get => new(_robloxTextStrokeColor.R, _robloxTextStrokeColor.G, _robloxTextStrokeColor.B, 1);
		set { _robloxTextStrokeColor = new(value.R, value.G, value.B, _robloxTextStrokeColor.A); ApplyRobloxTextStroke(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("TextStrokeTransparency")]
	public float RobloxTextStrokeTransparency
	{
		get => 1 - _robloxTextStrokeColor.A;
		set { if (!float.IsFinite(value)) return; _robloxTextStrokeColor.A = 1 - Mathf.Clamp(value, 0, 1); ApplyRobloxTextStroke(); OnPropertyChanged(); }
	}
	[Editable, ScriptLegacyProperty("TextWrapped")]
	public bool RobloxTextWrapped
	{
		get => _robloxTextWrapped;
		set { _robloxTextWrapped = value; _textEdit.WrapMode = value ? TextEdit.LineWrappingMode.Boundary : TextEdit.LineWrappingMode.None; OnPropertyChanged(); }
	}
	[ScriptLegacyProperty("TextXAlignment")]
	public RobloxEnumItem RobloxTextXAlignment
	{
		get => RobloxEnumLibrary.CreateItem("TextXAlignment", JustifyText.ToString());
		set => JustifyText = value.Name.Equals("Left", StringComparison.OrdinalIgnoreCase) ? TextHorizontalAlignmentEnum.Left :
			value.Name.Equals("Right", StringComparison.OrdinalIgnoreCase) ? TextHorizontalAlignmentEnum.Right : TextHorizontalAlignmentEnum.Center;
	}
	[ScriptLegacyProperty("TextYAlignment")]
	public RobloxEnumItem RobloxTextYAlignment
	{
		get => _robloxTextYAlignment;
		set { _robloxTextYAlignment = value; OnPropertyChanged(); }
	}
	[Editable]
	public int RobloxTextYAlignmentValue
	{
		get => RobloxTextYAlignment.Value;
		set => RobloxTextYAlignment = new("TextYAlignment", value switch { 0 => "Top", 2 => "Bottom", _ => "Center" }, value);
	}
	[Editable, ScriptLegacyProperty("ClearTextOnFocus")]
	public bool RobloxClearTextOnFocus { get; set; }
	[Editable, ScriptLegacyProperty("MultiLine")]
	public bool RobloxMultiLine { get => MultiLine; set => MultiLine = value; }
	[Editable, ScriptLegacyProperty("PlaceholderText")]
	public string RobloxPlaceholderText { get => Placeholder; set => Placeholder = value; }

	[ScriptLegacyProperty("TextEditable")]
	public bool RobloxTextEditable { get => !ReadOnly; set => ReadOnly = !value; }

	[ScriptLegacyProperty("PlaceholderColor3")]
	public Color RobloxPlaceholderColor3
	{
		get => _lineEdit.GetThemeColor("font_placeholder_color");
		set
		{
			_textEdit.AddThemeColorOverride("font_placeholder_color", value);
			_lineEdit.AddThemeColorOverride("font_placeholder_color", value);
			OnPropertyChanged();
		}
	}
	private readonly TextEdit _textEdit = new();
	private readonly LineEdit _lineEdit = new();

	private Color _textColor;
	private Color _robloxTextStrokeColor = new(0, 0, 0, 0);
	private bool _robloxTextWrapped;
	private RobloxEnumItem _robloxTextYAlignment = new("TextYAlignment", "Center", 1);
	private float _fontSize;
	private bool _autoSize;
	private float _maxAutoSize;
	private TextHorizontalAlignmentEnum _justify;
	private bool _multiLine;
	private string _placeholder = "";
	private Color _placeholderColor;
	private Color _readOnlyColor;
	private bool _readOnly;
	private BuiltInFontAsset.BuiltInTextFontPresetEnum _fontPreset;
	private FontAsset? _fontAsset;
	private Action<Resource>? _fontLoadedHandler;
	private Action? _fontDeletedHandler;
	private int _fontAssetGeneration;

	[Editable, ScriptProperty]
	public string Text
	{
		get
		{
			if (_lineEdit.Visible)
			{
				return _lineEdit.Text;
			}
			else if (_textEdit.Visible)
			{
				return _textEdit.Text;
			}
			return "";
		}
		set
		{
			_lineEdit.Text = value;
			_textEdit.Text = value;
			UpdateTextSize();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color TextColor
	{
		get => _textColor;
		set
		{
			_textColor = value;
			_textEdit.AddThemeColorOverride("font_color", _textColor);
			_lineEdit.AddThemeColorOverride("font_color", _textColor);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public TextHorizontalAlignmentEnum JustifyText
	{
		get => _justify;
		set
		{
			_justify = value;

			switch (value)
			{
				case TextHorizontalAlignmentEnum.Left:
					_lineEdit.Alignment = Godot.HorizontalAlignment.Left;
					break;
				case TextHorizontalAlignmentEnum.Right:
					_lineEdit.Alignment = Godot.HorizontalAlignment.Right;
					break;
				case TextHorizontalAlignmentEnum.Center:
					_lineEdit.Alignment = Godot.HorizontalAlignment.Center;
					break;
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float FontSize
	{
		get => _fontSize;
		set
		{
			_fontSize = value;
			UpdateTextSize();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool AutoSize
	{
		get => _autoSize;
		set
		{
			bool changed = _autoSize != value;
			if (changed && _autoSize) NodeControl.Resized -= UpdateTextSize;

			_autoSize = value;
			if (changed && _autoSize) NodeControl.Resized += UpdateTextSize;

			UpdateTextSize();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float MaxAutoSize
	{
		get => _maxAutoSize;
		set
		{
			_maxAutoSize = value;
			UpdateTextSize();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool MultiLine
	{
		get => _multiLine;
		set
		{
			if (_multiLine != value)
			{
				string currentText = _multiLine ? _textEdit.Text : _lineEdit.Text;
				if (value) _textEdit.Text = currentText;
				else _lineEdit.Text = currentText;
			}
			_multiLine = value;
			_textEdit.Visible = _multiLine;
			_lineEdit.Visible = !_multiLine;
			UpdateTextSize();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public string Placeholder
	{
		get => _placeholder;
		set
		{
			_placeholder = value;
			_textEdit.PlaceholderText = _placeholder;
			_lineEdit.PlaceholderText = _placeholder;
			UpdateTextSize();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color PlaceholderColor
	{
		get => _placeholderColor;
		set
		{
			_placeholderColor = value;
			_textEdit.AddThemeColorOverride("font_placeholder_color", _placeholderColor);
			_lineEdit.AddThemeColorOverride("font_placeholder_color", _placeholderColor);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color ReadOnlyColor
	{
		get => _readOnlyColor;
		set
		{
			_readOnlyColor = value;
			_textEdit.AddThemeColorOverride("font_readonly_color", _readOnlyColor);
			_lineEdit.AddThemeColorOverride("font_uneditable_color", _readOnlyColor);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool ReadOnly
	{
		get => _readOnly;
		set
		{
			_readOnly = value;
			_textEdit.Editable = !_readOnly;
			_lineEdit.Editable = !_readOnly;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public FontAsset? FontAsset
	{
		get => _fontAsset;
		set
		{
			if (ReferenceEquals(_fontAsset, value)) return;
			int generation = unchecked(++_fontAssetGeneration);
			if (_fontAsset != null)
			{
				if (_fontLoadedHandler != null) _fontAsset.ResourceLoaded -= _fontLoadedHandler;
				if (_fontDeletedHandler != null) _fontAsset.Deleted -= _fontDeletedHandler;
				_fontAsset.UnlinkFrom(this);
			}
			_fontAsset = value;
			_fontLoadedHandler = null;
			_fontDeletedHandler = null;
			if (value != null && IsCurrentFontBinding(value, generation))
			{
				value.LinkTo(this);
				_fontLoadedHandler = resource => OnFontLoaded(value, generation, resource);
				_fontDeletedHandler = () => OnFontAssetDeleted(value, generation);
				value.ResourceLoaded += _fontLoadedHandler;
				value.Deleted += _fontDeletedHandler;

				if (value.IsResourceLoaded && value.Resource != null)
				{
					OnFontLoaded(value, generation, value.Resource);
				}
				else
				{
					value.QueueLoadResource();
				}
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Use FontAsset instead"), CloneIgnore]
	public BuiltInFontAsset.BuiltInTextFontPresetEnum Font
	{
		get => _fontPreset;
		set
		{
			_fontPreset = value;
			FontAsset = new BuiltInFontAsset()
			{
				FontPreset = _fontPreset
			};
		}
	}

	[ScriptProperty] public PTSignal<string> Submitted { get; private set; } = new();
	[ScriptProperty] public PTSignal<string> Changed { get; private set; } = new();
	[ScriptProperty] public PTSignal FocusEnter { get; private set; } = new();
	[ScriptProperty] public PTSignal FocusExit { get; private set; } = new();
	[ScriptLegacyProperty("Focused")] public PTSignal RobloxFocused => FocusEnter;
	[ScriptLegacyProperty("FocusLost")] public PTSignal<bool> RobloxFocusLost { get; private set; } = new();
	private bool _submittedSinceFocus;

	private void OnFontLoaded(Resource resource)
	{
		_textEdit.AddThemeFontOverride("font", (Font)resource);
		_lineEdit.AddThemeFontOverride("font", (Font)resource);
		UpdateTextSize();
	}

	private bool IsCurrentFontBinding(FontAsset asset, int generation)
		=> !IsDeleted && !asset.IsDeleted && generation == _fontAssetGeneration && ReferenceEquals(_fontAsset, asset);

	private void OnFontAssetDeleted(FontAsset asset, int generation)
	{
		if (!IsDeleted && generation == _fontAssetGeneration && ReferenceEquals(_fontAsset, asset)) FontAsset = null;
	}

	private void OnFontLoaded(FontAsset asset, int generation, Resource resource)
	{
		if (!IsCurrentFontBinding(asset, generation)) return;
		OnFontLoaded(resource);
	}

	private void ApplyRobloxTextStroke()
	{
		_textEdit.AddThemeColorOverride("font_outline_color", _robloxTextStrokeColor);
		_lineEdit.AddThemeColorOverride("font_outline_color", _robloxTextStrokeColor);
		int width = _robloxTextStrokeColor.A > 0 ? 1 : 0;
		_textEdit.AddThemeConstantOverride("outline_size", width);
		_lineEdit.AddThemeConstantOverride("outline_size", width);
	}

	private void UpdateTextSize()
	{
		if (_autoSize)
		{
			string textDisplayed = !string.IsNullOrEmpty(Text) ? Text : _placeholder;
			float autoSize = TextUtils.BoundsToTextSize(_textEdit.GetThemeFont("font"), textDisplayed, NodeControl.Size, _multiLine) / UILabel.FontScaleConversion;
			if (_maxAutoSize > 0 && autoSize > _maxAutoSize) SetTextSize(_maxAutoSize);
			else SetTextSize(autoSize);
		}
		else SetTextSize(_fontSize);
	}

	private void SetTextSize(float size)
	{
		int setto = Convert.ToInt32(size * UILabel.FontScaleConversion);
		_textEdit.AddThemeFontSizeOverride("font_size", setto);
		_lineEdit.AddThemeFontSizeOverride("font_size", setto);
	}

	public override void Init()
	{
		GDNode.AddChild(_textEdit, false, Node.InternalMode.Front);
		GDNode.AddChild(_lineEdit, false, Node.InternalMode.Front);
		_textEdit.SetAnchorsPreset(Control.LayoutPreset.FullRect);
		_lineEdit.SetAnchorsPreset(Control.LayoutPreset.FullRect);

		_textEdit.ContextMenuEnabled = false;
		_lineEdit.ContextMenuEnabled = false;

		StyleBoxEmpty empty = new();

		_textEdit.AddThemeStyleboxOverride("normal", empty);
		_textEdit.AddThemeStyleboxOverride("read_only", empty);
		_textEdit.AddThemeStyleboxOverride("focus", empty);
		_lineEdit.AddThemeStyleboxOverride("normal", empty);
		_lineEdit.AddThemeStyleboxOverride("read_only", empty);
		_lineEdit.AddThemeStyleboxOverride("focus", empty);
		_textEdit.MouseDefaultCursorShape = _lineEdit.MouseDefaultCursorShape = Control.CursorShape.Ibeam;
		_textEdit.AddThemeConstantOverride("line_spacing", 0);

		// Set pass
		_textEdit.MouseFilter = Control.MouseFilterEnum.Pass;
		_lineEdit.MouseFilter = Control.MouseFilterEnum.Pass;

		// Register focus enter/exit
		_textEdit.FocusEntered += OnTextEditFocusEntered;
		_textEdit.FocusExited += OnTextEditFocusExited;
		_lineEdit.FocusEntered += OnLineEditFocusEntered;
		_lineEdit.FocusExited += OnLineEditFocusExited;

		// Register text changed
		_textEdit.TextChanged += OnTextEditTextChanged;
		_lineEdit.TextChanged += OnLineEditTextChanged;
		_lineEdit.TextSubmitted += OnLineEditTextSubmitted;

		Text = "";
		Placeholder = "Type here...";
		TextColor = new(0, 0, 0);
		PlaceholderColor = new(0, 0, 0, 0.5f);
		ReadOnlyColor = new(0, 0, 0, 0.2f);
		MultiLine = false;
		FontSize = 16;
		AutoSize = false;
		ReadOnly = false;

		base.Init();
	}

	public override void PreDelete()
	{
		unchecked { _fontAssetGeneration++; }
		if (_fontAsset != null)
		{
			if (_fontLoadedHandler != null) _fontAsset.ResourceLoaded -= _fontLoadedHandler;
			if (_fontDeletedHandler != null) _fontAsset.Deleted -= _fontDeletedHandler;
			_fontAsset.UnlinkFrom(this);
		}
		_fontAsset = null;
		_fontLoadedHandler = null;
		_fontDeletedHandler = null;
		if (_autoSize)
		{
			NodeControl.Resized -= UpdateTextSize;
			_autoSize = false;
		}

		_textEdit.FocusEntered -= OnTextEditFocusEntered;
		_textEdit.FocusExited -= OnTextEditFocusExited;
		_lineEdit.FocusEntered -= OnLineEditFocusEntered;
		_lineEdit.FocusExited -= OnLineEditFocusExited;

		_textEdit.TextChanged -= OnTextEditTextChanged;
		_lineEdit.TextChanged -= OnLineEditTextChanged;
		_lineEdit.TextSubmitted -= OnLineEditTextSubmitted;

		base.PreDelete();
	}

	[ScriptMethod]
	public void Focus()
	{
		if (_textEdit.Visible) { _textEdit.GrabFocus(); }
		if (_lineEdit.Visible) { _lineEdit.GrabFocus(); }
	}

	[ScriptLegacyMethod("CaptureFocus")]
	public void RobloxCaptureFocus() => Focus();

	[ScriptLegacyMethod("ReleaseFocus")]
	public void RobloxReleaseFocus(bool submitted = false)
	{
		if (!RobloxIsFocused()) return;
		_submittedSinceFocus = submitted;
		if (_textEdit.HasFocus()) _textEdit.ReleaseFocus();
		if (_lineEdit.HasFocus()) _lineEdit.ReleaseFocus();
	}

	[ScriptLegacyMethod("IsFocused")]
	public bool RobloxIsFocused() => _textEdit.HasFocus() || _lineEdit.HasFocus();

	private void PrepareRobloxFocus()
	{
		_submittedSinceFocus = false;
		if (RobloxClearTextOnFocus && !string.IsNullOrEmpty(Text)) Text = "";
	}

	private void FinishRobloxFocus()
	{
		FocusExit.Invoke();
		RobloxFocusLost.Invoke(_submittedSinceFocus);
		_submittedSinceFocus = false;
	}

	private void OnTextEditFocusEntered()
	{
		PrepareRobloxFocus();
		FocusEnter.Invoke();
	}

	private void OnTextEditFocusExited()
	{
		FinishRobloxFocus();
	}

	private void OnLineEditFocusEntered()
	{
		PrepareRobloxFocus();
		FocusEnter.Invoke();
	}

	private void OnLineEditFocusExited()
	{
		FinishRobloxFocus();
	}

	private void OnTextEditTextChanged()
	{
		Changed.Invoke(_textEdit.Text);
		UpdateTextSize();
	}

	private void OnLineEditTextChanged(string txt)
	{
		Changed.Invoke(txt);
		UpdateTextSize();
	}

	private void OnLineEditTextSubmitted(string str)
	{
		_submittedSinceFocus = true;
		Submitted.Invoke(str);
	}
}
