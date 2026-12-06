// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;

namespace Polytoria.Datamodel;

[Abstract]
public abstract partial class Entity : RigidBody
{
	internal const uint CameraClipCollisionLayerMask = 1u << 5;

	private bool _isSpawn = false;

	private Color _color = new(1, 1, 1);
	private bool _castShadows = true;

	// These are BasePart semantics, not native Part-only semantics: imported
	// Roblox parts can be materialized as Mesh and must share the live aliases.
	[ScriptLegacyProperty("BrickColor")]
	public RobloxBrickColor RobloxBrickColor
	{
		get => RobloxBrickColor.FromColor(Color);
		set
		{
			Color next = value.ColorValue;
			Color = new Color(next.R, next.G, next.B, Color.A);
		}
	}

	[ScriptLegacyProperty("Transparency")]
	public float RobloxTransparency
	{
		get => 1f - Color.A;
		set { if (!float.IsFinite(value)) return; Color = new Color(Color.R, Color.G, Color.B, 1f - Mathf.Clamp(value, 0, 1)); }
	}

	[Editable, ScriptProperty]
	public virtual Color Color
	{
		get => _color;
		set
		{
			if (_color == value)
			{
				return;
			}

			_color = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(true)]
	public virtual bool CastShadows
	{
		get => _castShadows;
		set
		{
			if (_castShadows == value)
			{
				return;
			}

			_castShadows = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool IsSpawn
	{
		get => _isSpawn;
		set
		{
			if (_isSpawn == value)
			{
				return;
			}

			_isSpawn = value;
			UpdateSpawnPointRegistration();
		}
	}

	private void UpdateSpawnPointRegistration()
	{
		World? root = Root;
		if (root?.Environment == null) return;
		if (_isSpawn && !IsDeleted && IsDescendantOf(root.Environment))
			root.Environment.RegisterSpawnPoint(this);
		else
			root.Environment.UnregisterSpawnPoint(this);
	}

	public override void EnterTree()
	{
		base.EnterTree();
		UpdateSpawnPointRegistration();
	}

	public override void ExitTree()
	{
		Root?.Environment?.UnregisterSpawnPoint(this);
		base.ExitTree();
	}

	public override void Init()
	{
		base.Init();
		UpdateCamLayer();
	}

	public override void PreDelete()
	{
		Root?.Environment?.UnregisterSpawnPoint(this);
		base.PreDelete();
	}

	internal void UpdateCamLayer()
	{
		ApplyCollisionObjectLayers();
	}

	protected override uint GetAppliedCollisionLayers()
	{
		uint layers = base.GetAppliedCollisionLayers();

		return Color.A > 0.5f
			? layers | CameraClipCollisionLayerMask
			: layers & ~CameraClipCollisionLayerMask;
	}
}
