// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Client.Settings;
using System.Linq;

namespace Polytoria.Client.UI;

public sealed partial class UIMenuSettings : UIMenuViewBase
{
	[Export] private Control _viewContainer = null!;
	[Export] private VBoxContainer _categoryContainer = null!;

	private readonly ButtonGroup _categoryButtonGroup = new();
	private readonly System.Collections.Generic.Dictionary<string, Button> _categoryButtons = [];
	private readonly System.Collections.Generic.Dictionary<Button, Label> _categoryLabels = [];
	private readonly System.Collections.Generic.Dictionary<Button, TextureRect> _categoryIcons = [];
	private PanelContainer _categoriesPanel = null!;
	private float _desktopCategoriesWidth;
	private string? _currentSectionKey;


	public override void _Ready()
	{
		_categoriesPanel = GetNode<PanelContainer>("Categories");
		_desktopCategoriesWidth = _categoriesPanel.CustomMinimumSize.X;
		BuildCategories();
		Resized += SyncResponsiveLayout;
		SyncResponsiveLayout();
		base._Ready();
	}

	public override void _ExitTree()
	{
		Resized -= SyncResponsiveLayout;
		base._ExitTree();
	}

	public override void ShowView()
	{
		string firstSection = ClientSettingsRegistry.Sections.OrderBy(s => s.SortOrder).First().Key;
		SwitchSection(firstSection);
		base.ShowView();
	}

	private void BuildCategories()
	{
		_categoryButtons.Clear();
		_categoryLabels.Clear();
		_categoryIcons.Clear();

		foreach (Node child in _categoryContainer.GetChildren())
		{
			child.QueueFree();
		}

		foreach (var section in ClientSettingsRegistry.Sections.OrderBy(s => s.SortOrder))
		{
			string sectionKey = section.Key;
			Button btn = CreateCategoryButton(section);
			btn.ButtonGroup = _categoryButtonGroup;

			btn.Pressed += () => SwitchSection(sectionKey);
			_categoryContainer.AddChild(btn);
			_categoryButtons[sectionKey] = btn;
		}
	}

	private Button CreateCategoryButton(Shared.Settings.SettingSectionDef section)
	{
		Button btn = new()
		{
			ToggleMode = true,
			CustomMinimumSize = new Vector2(0, 50),
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
			TooltipText = section.Label,
			MouseDefaultCursorShape = CursorShape.PointingHand,
			Text = string.Empty,
			FocusMode = FocusModeEnum.All
		};

		HBoxContainer layout = new()
		{
			MouseFilter = MouseFilterEnum.Ignore
		};
		layout.AddThemeConstantOverride("separation", 12);
		layout.SetAnchorsPreset(LayoutPreset.FullRect);
		layout.OffsetLeft = 16;
		layout.OffsetRight = -16;
		btn.AddChild(layout);

		if (!string.IsNullOrEmpty(section.IconPath))
		{
			TextureRect icon = new()
			{
				MouseFilter = MouseFilterEnum.Ignore,
				CustomMinimumSize = new Vector2(28, 0),
				Texture = GD.Load<Texture2D>(section.IconPath),
				ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
				StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered
			};
			layout.AddChild(icon);
			_categoryIcons[btn] = icon;
		}

		Label label = new()
		{
			MouseFilter = MouseFilterEnum.Ignore,
			Text = section.Label,
			VerticalAlignment = VerticalAlignment.Center
		};
		label.AddThemeFontSizeOverride("font_size", 16);
		layout.AddChild(label);
		_categoryLabels[btn] = label;

		return btn;
	}

	private void SyncResponsiveLayout()
	{
		if (!GodotObject.IsInstanceValid(_categoriesPanel) || !IsInsideTree()) return;
		bool compact = Size.X < 600f;
		_categoriesPanel.CustomMinimumSize = new Vector2(compact ? 112f : _desktopCategoriesWidth, 0f);
		foreach (var pair in _categoryLabels)
		{
			pair.Value.Visible = true;
			pair.Value.AutowrapMode = compact ? TextServer.AutowrapMode.WordSmart : TextServer.AutowrapMode.Off;
			pair.Value.AddThemeFontSizeOverride("font_size", compact ? 12 : 16);
			if (pair.Key.GetNodeOrNull<HBoxContainer>("Layout") is { } layout)
				layout.Alignment = compact ? BoxContainer.AlignmentMode.Center : BoxContainer.AlignmentMode.Begin;
			if (_categoryIcons.TryGetValue(pair.Key, out TextureRect? icon))
				icon.Visible = !compact;
		}
	}

	private void SwitchSection(string key)
	{
		if (_currentSectionKey == key)
		{
			return;
		}

		_currentSectionKey = key;
		UpdateCategoryButtons();

		foreach (Node child in _viewContainer.GetChildren())
		{
			child.QueueFree();
		}

		SettingsSectionPage page = new()
		{
			SectionKey = key
		};

		_viewContainer.AddChild(page);
	}

	private void UpdateCategoryButtons()
	{
		foreach (var pair in _categoryButtons)
		{
			pair.Value.SetPressedNoSignal(pair.Key == _currentSectionKey);
		}
	}
}
