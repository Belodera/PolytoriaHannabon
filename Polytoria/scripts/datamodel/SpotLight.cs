// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
#if CREATOR
using Polytoria.Creator.Spatial;
#endif

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class SpotLight : Light
{
	internal SpotLight3D GDSpotLight = null!;
	private float _range = 30;
	private float _angle = 30;
	private int _robloxFaceValue = 5;
	private bool _hasRobloxFace;

	[Editable, SyncVar(ServerOnly = true)]
	public int RobloxFaceValue
	{
		get => _robloxFaceValue;
		set { _hasRobloxFace = true; _robloxFaceValue = Mathf.Clamp(value, 0, 5); ApplyRobloxFace(); OnPropertyChanged(); }
	}

	[ScriptLegacyProperty("Face")]
	public RobloxEnumItem RobloxFace
	{
		get => new("NormalId", _robloxFaceValue switch { 0 => "Right", 1 => "Top", 2 => "Back", 3 => "Left", 4 => "Bottom", _ => "Front" }, _robloxFaceValue);
		set => RobloxFaceValue = value.Value;
	}
#if CREATOR
	private ConeSpatial _cone = null!;
#endif

	public override Node CreateGDNode()
	{
		Node3D n = new();
		SpotLight3D sl = new();
		n.AddChild(sl, @internal: Node.InternalMode.Back);
		sl.RotationDegrees = new(0, 180, 0); // Facing Z+
		GDLight = sl;
		GDSpotLight = sl;
		return n;
	}

	public override void Init()
	{
#if CREATOR
		GDNode.AddChild(_cone = new() { Visible = false }, @internal: Node.InternalMode.Back);
#endif

		base.Init();
		OnRobloxSourceClassChanged();
	}

	internal void OnRobloxSourceClassChanged()
	{
		if (_hasRobloxFace || RobloxSourceClass is "SpotLight" or "SurfaceLight") ApplyRobloxFace();
		else if (GodotObject.IsInstanceValid(GDSpotLight))
		{
			GDSpotLight.RotationDegrees = new(0, 180, 0);
			GDSpotLight.Position = Vector3.Zero;
		}
		ApplyAngle();
	}

	private void ApplyRobloxFace()
	{
		if (!GodotObject.IsInstanceValid(GDSpotLight)) return;
		GDSpotLight.RotationDegrees = _robloxFaceValue switch
		{
			0 => new(0, 90, 0), 1 => new(90, 0, 0), 2 => new(0, 180, 0),
			3 => new(0, -90, 0), 4 => new(-90, 0, 0), _ => Vector3.Zero,
		};
		ApplySurfaceOrigin();
	}

	private void ApplySurfaceOrigin()
	{
		if (!GodotObject.IsInstanceValid(GDSpotLight)) return;
		GDSpotLight.Position = Vector3.Zero;
		if (RobloxSourceClass != "SurfaceLight" || Parent is not Physical part) return;
		Vector3 direction = _robloxFaceValue switch
		{
			0 => Vector3.Left, 1 => Vector3.Up, 2 => Vector3.Back,
			3 => Vector3.Right, 4 => Vector3.Down, _ => Vector3.Forward,
		};
		GDSpotLight.Position = direction * (part.NodeSize.Abs() * 0.5f + Vector3.One * 0.001f);
	}

	public override void EnterTree()
	{
		base.EnterTree();
		ApplySurfaceOrigin();
	}

	internal override void OnNodeSizeChanged(Vector3 newSize)
	{
		base.OnNodeSizeChanged(newSize);
		if (RobloxSourceClass == "SurfaceLight") ApplySurfaceOrigin();
	}

	public override void InitOverrides()
	{
		Range = 30;
		Angle = 30;
		base.InitOverrides();
	}

	[Editable, ScriptProperty]
	public float Range
	{
		get => _range;
		set
		{
			_range = value;
			GDSpotLight.SpotRange = value;
#if CREATOR
			_cone.Range = value;
#endif
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float Angle
	{
		get => _angle;
		set
		{
			if (!float.IsFinite(value)) return;
			_angle = value;
			ApplyAngle();
#if CREATOR
			_cone.Angle = value;
#endif
			OnPropertyChanged();
		}
	}

	private void ApplyAngle()
	{
		if (!GodotObject.IsInstanceValid(GDSpotLight)) return;
		float radius = RobloxSourceClass is "SpotLight" or "SurfaceLight" ? _angle / 2 : _angle;
		GDSpotLight.SpotAngle = Mathf.Clamp(radius, 0, 90);
	}

#if CREATOR
	public override void CreatorSelected()
	{
		_cone.Visible = true;
		base.CreatorSelected();
	}

	public override void CreatorDeselected()
	{
		_cone.Visible = false;
		base.CreatorDeselected();
	}
#endif
}
