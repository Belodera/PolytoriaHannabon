// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Data;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class UIStroke : Instance
{
	private UIScale _thickness;
	private Color _color = new(0, 0, 0);
	private bool _enabled = true;
	private Panel? _strokePanel;
	private StyleBoxFlat? _strokeStyleBox;
	private bool _strokeControllerRegistered;
	private bool _strokeControllerInTree;

	[Editable, ScriptProperty]
	public UIScale Thickness
	{
		get => _thickness;
		set
		{
			_thickness = value;
			ApplyToParent();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color Color
	{
		get => _color;
		set
		{
			_color = new Color(value.R, value.G, value.B, _color.A);
			ApplyToParent();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(true)]
	public bool Enabled
	{
		get => _enabled;
		set
		{
			if (_enabled == value) return;
			_enabled = value;
			if (GetParent() is UIField parentField && _strokeControllerInTree && !IsHidden)
			{
				if (_enabled && !_strokeControllerRegistered)
				{
					parentField.OnStrokeControllerEnter();
					_strokeControllerRegistered = true;
				}
				else if (!_enabled && _strokeControllerRegistered)
				{
					parentField.OnStrokeControllerExit();
					_strokeControllerRegistered = false;
				}
			}
			ApplyToParent();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0f)]
	public float Transparency
	{
		get => 1f - _color.A;
		set
		{
			if (!float.IsFinite(value)) throw new System.ArgumentOutOfRangeException(nameof(value));
			_color.A = 1f - Mathf.Clamp(value, 0f, 1f);
			ApplyToParent();
			OnPropertyChanged();
		}
	}

	public override void EnterTree()
	{
		_strokeControllerInTree = true;
		if (Parent is UIField field)
		{
			field.TransformChanged.Connect(OnParentTransformChanged);
			if (!IsHidden && _enabled)
			{
				field.OnStrokeControllerEnter();
				_strokeControllerRegistered = true;
			}
		}

		ApplyToParent();
		base.EnterTree();
	}

	public override void ExitTree()
	{
		_strokeControllerInTree = false;
		if (Parent is UIField field)
		{
			field.TransformChanged.Disconnect(OnParentTransformChanged);
			if (_strokeControllerRegistered)
			{
				field.OnStrokeControllerExit();
				_strokeControllerRegistered = false;
			}
		}

		CleanupStrokePanel();
		base.ExitTree();
	}

	public override void PreDelete()
	{
		_strokeControllerInTree = false;
		if (Parent is UIField field)
		{
			field.TransformChanged.Disconnect(OnParentTransformChanged);
			if (_strokeControllerRegistered)
			{
				field.OnStrokeControllerExit();
				_strokeControllerRegistered = false;
			}
		}

		CleanupStrokePanel();
		base.PreDelete();
	}

	public override void HiddenChanged(bool to)
	{
		if (Parent is UIField field)
		{
			if (to || !_enabled)
			{
				if (_strokeControllerRegistered)
				{
					field.OnStrokeControllerExit();
					_strokeControllerRegistered = false;
				}
				CleanupStrokePanel();
			}
			else
			{
				if (!_strokeControllerRegistered)
				{
					field.OnStrokeControllerEnter();
					_strokeControllerRegistered = true;
				}
				ApplyToParent();
			}
		}

		base.HiddenChanged(to);
	}

	private void ApplyToParent()
	{
		if (IsHidden || !_enabled || Parent is not UIField field || field.NodeControl == null)
			return;

		float parentSize = Mathf.Min(field.AbsoluteSize.X, field.AbsoluteSize.Y);
		int width = Mathf.RoundToInt(Mathf.Max(0, _thickness.Compute(parentSize)));
		field.InternalSetStroke(width, _color);

		if (_strokeStyleBox != null)
		{
			var corners = field.InternalGetCorners();
			_strokeStyleBox.CornerRadiusTopLeft = Mathf.RoundToInt(corners.TopLeft);
			_strokeStyleBox.CornerRadiusTopRight = Mathf.RoundToInt(corners.TopRight);
			_strokeStyleBox.CornerRadiusBottomLeft = Mathf.RoundToInt(corners.BottomLeft);
			_strokeStyleBox.CornerRadiusBottomRight = Mathf.RoundToInt(corners.BottomRight);
		}

		if (field.NodeControl is not Panel)
			EnsureStrokePanel(field);
	}

	private void EnsureStrokePanel(UIField field)
	{
		if (_strokePanel != null) return;

		var corners = field.InternalGetCorners();
		StyleBoxFlat sb = new()
		{
			AntiAliasing = true,
			AntiAliasingSize = 1,
			CornerDetail = 20,
			CornerRadiusTopLeft = Mathf.RoundToInt(corners.TopLeft),
			CornerRadiusTopRight = Mathf.RoundToInt(corners.TopRight),
			CornerRadiusBottomLeft = Mathf.RoundToInt(corners.BottomLeft),
			CornerRadiusBottomRight = Mathf.RoundToInt(corners.BottomRight),
		};

		_strokeStyleBox = sb;
		_strokePanel = UIField.CreateOverlayPanel();
		_strokePanel.AddThemeStyleboxOverride("panel", sb);

		field.NodeControl.AddChild(_strokePanel);
		field.NodeControl.MoveChild(_strokePanel, 0);
	}

	private void CleanupStrokePanel()
	{
		_strokePanel?.QueueFree();
		_strokePanel = null;
		_strokeStyleBox = null;
	}

	private void OnParentTransformChanged()
	{
		ApplyToParent();
	}
}
