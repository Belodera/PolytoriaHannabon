using Godot;
using Polytoria.Shared.Settings;
using System.Linq;

namespace Polytoria.Client.UI;

public sealed partial class SettingRow : PanelContainer
{
	public SettingDef Definition = null!;
	public ISettingsContext Context = null!;
	private GridContainer _rowLayout = null!;
	private Control _settingField = null!;

	public override void _Ready()
	{
		_rowLayout = new GridContainer { Columns = 2 };
		_rowLayout.Resized += SyncResponsiveLayout;
		AddChild(_rowLayout);

		VBoxContainer textLayout = new()
		{
			SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
		};
		_rowLayout.AddChild(textLayout);

		Label title = new() { Text = Definition.Label };
		title.AddThemeFontSizeOverride("font_size", 24);
		title.AutowrapMode = TextServer.AutowrapMode.WordSmart;
		textLayout.AddChild(title);

		if (!string.IsNullOrEmpty(Definition.Description))
		{
			Label desc = new()
			{
				Text = Definition.Description,
				AutowrapMode = TextServer.AutowrapMode.WordSmart
			};
			desc.AddThemeColorOverride("font_color", new Color(0.6f, 0.6f, 0.6f));
			textLayout.AddChild(desc);
		}

		if (Definition.RequiresRestart)
		{
			Label restart = new()
			{
				Text = "Requires restart"
			};
			restart.AddThemeColorOverride("font_color", new Color(1f, 0.6f, 0.6f));
			restart.AddThemeFontSizeOverride("font_size", 14);
			textLayout.AddChild(restart);
		}

		_settingField = SettingFieldFactory.Create(Definition);
		_settingField.CustomMinimumSize = new Vector2(220, 0);
		_settingField.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_rowLayout.AddChild(_settingField);
		SyncResponsiveLayout();

		if (Definition.Conditions != null)
		{
			Visible = Definition.Conditions.Any((cond) =>
			{
				object? value = Context.GetUntyped(cond.Target);
				return cond.UntypedPredicate(value);
			});
		}

		Context.Changed += OnExternalChanged;

		base._Ready();
	}

	private void SyncResponsiveLayout()
	{
		if (!GodotObject.IsInstanceValid(_rowLayout) || !GodotObject.IsInstanceValid(_settingField)) return;
		bool compact = _rowLayout.Size.X < 520f;
		_rowLayout.Columns = compact ? 1 : 2;
		_settingField.CustomMinimumSize = new Vector2(compact ? 0f : 220f, 0f);
	}

	private void OnExternalChanged(SettingChangedEvent e)
	{
		if (Definition.Conditions != null)
		{
			var match = Definition.Conditions.Where(c => c.Target == e.Key);
			if (match.Any())
				Visible = match.Any(c => c.UntypedPredicate(e.NewValue));
		}
	}

	public override void _ExitTree()
	{
		Context?.Changed -= OnExternalChanged;
		base._ExitTree();
	}
}
