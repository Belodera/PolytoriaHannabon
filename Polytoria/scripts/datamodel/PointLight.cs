// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
#if CREATOR
using Polytoria.Creator.Spatial;

#endif

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class PointLight : Light
{
	internal OmniLight3D GDOmniLight = null!;
	private const float RangeConversion = 3.0f;
	private float _range = 30f;
#if CREATOR
	private SphereSpatial _sphere = null!;
#endif

	public override Node CreateGDNode()
	{
		Node3D n = new();
		OmniLight3D sl = new();
		n.AddChild(sl, @internal: Node.InternalMode.Back);
		GDLight = sl;
		GDOmniLight = sl;
		return n;
	}

	public override void Init()
	{
#if CREATOR
		GDNode.AddChild(_sphere = new() { Visible = false }, @internal: Node.InternalMode.Back);
#endif
		base.Init();
		ApplyRange();
	}

	public override void InitOverrides()
	{
		Range = 30;
		base.InitOverrides();
	}

	[Editable, ScriptProperty, DefaultValue(30f)]
	public float Range
	{
		get => _range;
		set
		{
			if (!float.IsFinite(value) || value < 0f) return;
			_range = value;
			ApplyRange();
			OnPropertyChanged();
		}
	}

	internal void ApplyRange()
	{
		float range = RobloxSourceClass == "PointLight" ? _range : _range / RangeConversion;
		if (GodotObject.IsInstanceValid(GDOmniLight)) GDOmniLight.OmniRange = range;
#if CREATOR
		if (GodotObject.IsInstanceValid(_sphere)) _sphere.Radius = range;
#endif
	}

#if CREATOR
	public override void CreatorSelected()
	{
		_sphere.Visible = true;
		base.CreatorSelected();
	}

	public override void CreatorDeselected()
	{
		_sphere.Visible = false;
		base.CreatorDeselected();
	}

#endif
}
