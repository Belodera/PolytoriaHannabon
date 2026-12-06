// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Resources;
using Polytoria.Enums;
using Polytoria.Utils;
using Polytoria.Compatibility.Roblox;
using System;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class UILabel : UIView
{
	private RobloxEnumItem _robloxFontEnum = RobloxEnumLibrary.CreateItem("Font", "SourceSans");
	[ScriptLegacyProperty("Font")]
	public RobloxEnumItem RobloxLegacyFont
	{
		get => _robloxFontEnum;
		set
		{
			if (value == null || value.EnumType != "Font") throw new System.ArgumentException("Expected Enum.Font");
			_robloxFontEnum = value;
			RobloxFont = value.Name;
			var (preset, weight, style) = ResolveRobloxFont(value.Name);
			_fontPreset = preset;
			FontAsset = new BuiltInFontAsset { FontPreset = preset, FontWeight = weight, FontStyle = style };
		}
	}

	internal static (BuiltInFontAsset.BuiltInTextFontPresetEnum Preset, FontWeightEnum Weight, FontStyleEnum Style) ResolveRobloxFont(string name)
	{
		var preset = name switch
		{
			"Code" or "RobotoMono" => BuiltInFontAsset.BuiltInTextFontPresetEnum.RobotoMono,
			"Arcade" => BuiltInFontAsset.BuiltInTextFontPresetEnum.PressStart2P,
			"Cartoon" => BuiltInFontAsset.BuiltInTextFontPresetEnum.ComicNeue,
			"SciFi" => BuiltInFontAsset.BuiltInTextFontPresetEnum.Orbitron,
			"Fantasy" => BuiltInFontAsset.BuiltInTextFontPresetEnum.Papyrus,
			"Bodoni" or "Garamond" or "Antique" or "Merriweather" => BuiltInFontAsset.BuiltInTextFontPresetEnum.Domine,
			"Kalam" => BuiltInFontAsset.BuiltInTextFontPresetEnum.Kalam,
			"FredokaOne" => BuiltInFontAsset.BuiltInTextFontPresetEnum.Fredoka,
			_ when name.StartsWith("Gotham", System.StringComparison.Ordinal) => BuiltInFontAsset.BuiltInTextFontPresetEnum.Montserrat,
			_ => BuiltInFontAsset.BuiltInTextFontPresetEnum.SourceSans,
		};
		var weight = name.EndsWith("Semibold", System.StringComparison.Ordinal) ? FontWeightEnum.SemiBold
			: name.EndsWith("ExtraBold", System.StringComparison.Ordinal) ? FontWeightEnum.ExtraBold
			: name.EndsWith("Bold", System.StringComparison.Ordinal) ? FontWeightEnum.Bold
			: name.EndsWith("Black", System.StringComparison.Ordinal) ? FontWeightEnum.Black
			: name.EndsWith("Medium", System.StringComparison.Ordinal) ? FontWeightEnum.Medium
			: name.EndsWith("Light", System.StringComparison.Ordinal) ? FontWeightEnum.Light : FontWeightEnum.Regular;
		var style = name.EndsWith("Italic", System.StringComparison.Ordinal) ? FontStyleEnum.Italic : FontStyleEnum.Normal;
		return (preset, weight, style);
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

	[Editable, ScriptLegacyProperty("TextStrokeColor3")]
	public Color RobloxTextStrokeColor3
	{
		get => new(OutlineColor.R, OutlineColor.G, OutlineColor.B, 1);
		set => OutlineColor = new(value.R, value.G, value.B, OutlineColor.A);
	}

	[Editable, ScriptLegacyProperty("TextStrokeTransparency")]
	public float RobloxTextStrokeTransparency
	{
		get => 1 - OutlineColor.A;
		set { if (float.IsFinite(value)) OutlineColor = new(OutlineColor.R, OutlineColor.G, OutlineColor.B, 1 - Mathf.Clamp(value, 0, 1)); }
	}

	[Editable, ScriptLegacyProperty("TextSize")]
	public float RobloxTextSize { get => FontSize * FontScaleConversion; set => FontSize = value / FontScaleConversion; }

	[Editable, ScriptLegacyProperty("TextScaled")]
	public bool RobloxTextScaled { get => AutoSize; set => AutoSize = value; }

	[ScriptLegacyProperty("TextXAlignment")]
	public RobloxEnumItem RobloxTextXAlignment
	{
		get => RobloxEnumLibrary.CreateItem("TextXAlignment", HorizontalAlignment.ToString());
		set => HorizontalAlignment = value.Name.Equals("Left", System.StringComparison.OrdinalIgnoreCase) ? TextHorizontalAlignmentEnum.Left :
			value.Name.Equals("Right", System.StringComparison.OrdinalIgnoreCase) ? TextHorizontalAlignmentEnum.Right : TextHorizontalAlignmentEnum.Center;
	}

	[ScriptLegacyProperty("TextYAlignment")]
	public RobloxEnumItem RobloxTextYAlignment
	{
		get => new("TextYAlignment", VerticalAlignment == TextVerticalAlignmentEnum.Middle ? "Center" : VerticalAlignment.ToString(), (int)VerticalAlignment);
		set => VerticalAlignment = value.Name.Equals("Top", System.StringComparison.OrdinalIgnoreCase) ? TextVerticalAlignmentEnum.Top :
			value.Name.Equals("Bottom", System.StringComparison.OrdinalIgnoreCase) ? TextVerticalAlignmentEnum.Bottom : TextVerticalAlignmentEnum.Middle;
	}

	private readonly Label _label = new();
	private readonly RichTextLabel _richLabel = new();

	private string _text = "";
	private Color _textColor;
	private float _fontSize;
	private bool _autoSize;
	private float _maxAutoSize;
	private bool _useRichText;
	private TextHorizontalAlignmentEnum _justify;
	private TextVerticalAlignmentEnum _verticalAlign;
	private BuiltInFontAsset.BuiltInTextFontPresetEnum _fontPreset;
	private FontAsset? _fontAsset;
	private Action<Resource>? _fontLoadedHandler;
	private Action? _fontDeletedHandler;
	private int _fontAssetGeneration;
	private float _outlineWidth;
	private Color _outlineColor;
	private TextTrimmingEnum _textTrimming;
	private bool _textWrapped;

	public const float FontScaleConversion = 1.35f;
	private int _appliedTextSize = -1;

	[Editable, ScriptProperty]
	public string Text
	{
		get => _text;
		set
		{
			if (_text == value && _richLabel.Text == value && _label.Text == value) return;
			_text = value;
			_richLabel.Text = _text;
			_label.Text = _text;
			UpdateText();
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
			_label.AddThemeColorOverride("font_color", _textColor);
			_richLabel.AddThemeColorOverride("default_color", _textColor);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float OutlineWidth
	{
		get => _outlineWidth;
		set
		{
			_outlineWidth = value;
			_label.AddThemeConstantOverride("outline_size", (int)value);
			_richLabel.AddThemeConstantOverride("outline_size", (int)value);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color OutlineColor
	{
		get => _outlineColor;
		set
		{
			_outlineColor = value;
			_label.AddThemeColorOverride("font_outline_color", value);
			_richLabel.AddThemeColorOverride("font_outline_color", value);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public TextHorizontalAlignmentEnum HorizontalAlignment
	{
		get => _justify;
		set
		{
			_justify = value;

			switch (value)
			{
				case TextHorizontalAlignmentEnum.Left:
					_label.HorizontalAlignment = Godot.HorizontalAlignment.Left;
					break;
				case TextHorizontalAlignmentEnum.Right:
					_label.HorizontalAlignment = Godot.HorizontalAlignment.Right;
					break;
				case TextHorizontalAlignmentEnum.Center:
					_label.HorizontalAlignment = Godot.HorizontalAlignment.Center;
					break;
			}

			_richLabel.HorizontalAlignment = _label.HorizontalAlignment;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public TextVerticalAlignmentEnum VerticalAlignment
	{
		get => _verticalAlign;
		set
		{
			_verticalAlign = value;

			switch (value)
			{
				case TextVerticalAlignmentEnum.Top:
					_label.VerticalAlignment = Godot.VerticalAlignment.Top;
					break;
				case TextVerticalAlignmentEnum.Middle:
					_label.VerticalAlignment = Godot.VerticalAlignment.Center;
					break;
				case TextVerticalAlignmentEnum.Bottom:
					_label.VerticalAlignment = Godot.VerticalAlignment.Bottom;
					break;
			}
			;

			_richLabel.VerticalAlignment = _label.VerticalAlignment;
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
			UpdateText();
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
			if (changed && _autoSize) NodeControl.Resized -= UpdateText;

			_autoSize = value;
			if (changed && _autoSize) NodeControl.Resized += UpdateText;

			UpdateText();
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
			UpdateText();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool UseRichText
	{
		get => _useRichText;
		set
		{
			_useRichText = value;
			_label.Visible = !_useRichText;
			_richLabel.Visible = _useRichText;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Export]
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

	[Editable, ScriptProperty, DefaultValue(TextTrimmingEnum.None)]
	public TextTrimmingEnum TextTrimming
	{
		get => _textTrimming;
		set
		{
			_textTrimming = value;
			_label.TextOverrunBehavior = value switch
			{
				TextTrimmingEnum.None => TextServer.OverrunBehavior.NoTrimming,
				TextTrimmingEnum.Character => TextServer.OverrunBehavior.TrimChar,
				TextTrimmingEnum.Word => TextServer.OverrunBehavior.TrimWord,
				TextTrimmingEnum.CharacterEllipsis => TextServer.OverrunBehavior.TrimEllipsis,
				TextTrimmingEnum.WordEllipsis => TextServer.OverrunBehavior.TrimWordEllipsis,
				_ => TextServer.OverrunBehavior.NoTrimming,
			};
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(true)]
	public bool TextWrapped
	{
		get => _textWrapped;
		set
		{
			_textWrapped = value;

			_label.AutowrapMode = _richLabel.AutowrapMode = _textWrapped ? TextServer.AutowrapMode.WordSmart : TextServer.AutowrapMode.Off;

			UpdateText();
			OnPropertyChanged();
		}
	}

	private void UpdateText()
	{
		float size;
		if (_autoSize)
		{
			size = TextUtils.BoundsToTextSize(_label.GetThemeFont("font"), _text, NodeControl.Size, _textWrapped) / FontScaleConversion;
			if (_maxAutoSize > 0) size = Mathf.Min(size, _maxAutoSize);
		}
		else size = _fontSize;
		if (FindChildByClass("RobloxUITextSizeConstraint") is RobloxUITextSizeConstraint constraint)
			size = Mathf.Clamp(size, constraint.MinTextSize, Mathf.Max(constraint.MinTextSize, constraint.MaxTextSize));
		SetTextSize(size);
	}

	internal void RefreshTextSize() => UpdateText();

	private void SetTextSize(float size)
	{
		int setto = (int)(size * FontScaleConversion);
		if (setto == _appliedTextSize && _label.HasThemeFontSizeOverride("font_size")
			&& _label.GetThemeFontSize("font_size") == setto
			&& _richLabel.HasThemeFontSizeOverride("normal_font_size")
			&& _richLabel.GetThemeFontSize("normal_font_size") == setto) return;
		_appliedTextSize = setto;
		_label.AddThemeFontSizeOverride("font_size", setto);
		_richLabel.AddThemeFontSizeOverride("normal_font_size", setto);
		_richLabel.AddThemeFontSizeOverride("bold_font_size", setto);
		_richLabel.AddThemeFontSizeOverride("bold_italics_font_size", setto);
		_richLabel.AddThemeFontSizeOverride("italics_font_size", setto);
		_richLabel.AddThemeFontSizeOverride("mono_font_size", setto);
	}

	private void OnFontLoaded(Resource resource)
	{
		_label.AddThemeFontOverride("font", (Font)resource);
		_richLabel.AddThemeFontOverride("normal_font", (Font)resource);
		_richLabel.AddThemeFontOverride("bold_font", (Font)resource);
		_richLabel.AddThemeFontOverride("bold_italics_font", (Font)resource);
		_richLabel.AddThemeFontOverride("italics_font", (Font)resource);
		_richLabel.AddThemeFontOverride("mono_font", (Font)resource);
		UpdateText();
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

	public override void Init()
	{
		GDNode.AddChild(_label, false, @internal: Node.InternalMode.Front);
		GDNode.AddChild(_richLabel, false, @internal: Node.InternalMode.Front);
		_richLabel.Text = "";
		_richLabel.BbcodeEnabled = true;
		_richLabel.ScrollActive = false;
		_richLabel.ShortcutKeysEnabled = false;
		_richLabel.MouseFilter = Control.MouseFilterEnum.Ignore;
		_richLabel.ClipContents = false;
		_richLabel.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
		_label.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

		_label.ClipContents = false;
		_label.MouseFilter = Control.MouseFilterEnum.Ignore;
		_label.AddThemeConstantOverride("line_spacing", 0);

		Text = "Text";
		TextColor = new(0, 0, 0);
		FontSize = 16;
		AutoSize = false;
		MaxAutoSize = 0;
		HorizontalAlignment = TextHorizontalAlignmentEnum.Center;
		VerticalAlignment = TextVerticalAlignmentEnum.Middle;
		UseRichText = false;
		OutlineWidth = 0;
		OutlineColor = new(0, 0, 0);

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
			NodeControl.Resized -= UpdateText;
			_autoSize = false;
		}

		base.PreDelete();
	}
}
