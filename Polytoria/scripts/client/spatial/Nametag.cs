// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel;
using Polytoria.Shared;

namespace Polytoria.Client;

public partial class Nametag : Node3D
{
	private Label _titleLabel = null!;
	private ProgressBar _healthBar = null!;
	private Node3D _nametag = null!;
	private double _visibilityRefreshIn;

	public NPC? Target;
	internal RobloxHumanoid? StandaloneHumanoid;

	public override void _Ready()
	{
		_nametag = Globals.CreateInstanceFromScene<Node3D>("res://scenes/client/spatial/nametag.tscn");
		AddChild(_nametag);
		_titleLabel = _nametag.GetNode<Label>("SubViewport/Control/Title");
		_healthBar = _nametag.GetNode<ProgressBar>("SubViewport/Control/Healthbar");
	}

	public override void _Process(double delta)
	{
		base._Process(delta);
		_visibilityRefreshIn -= delta;
		if (_visibilityRefreshIn > 0) return;
		_visibilityRefreshIn = 0.1;
		UpdateNameTag();
	}

	public void UpdateNameTag()
	{
		RobloxHumanoid? humanoid = StandaloneHumanoid ?? Target?.Character?.FindChild<RobloxHumanoid>("Humanoid");
		World? world = humanoid?.Root ?? Target?.Root;
		var viewer = world?.Players?.LocalPlayer;
		bool useNametag = world != null && (Target?.UseNametag ?? humanoid != null)
			&& (Target == null || Target != viewer) && humanoid?.RobloxDisplayDistanceTypeValue != 2;
		bool showName = useNametag;
		float health = humanoid?.Health ?? Target?.Health ?? 0;
		float maxHealth = humanoid?.MaxHealth ?? Target?.MaxHealth ?? 0;
		bool showHealth = useNametag && maxHealth > 0 && (humanoid?.RobloxHealthDisplayTypeValue switch
		{
			1 => true, 2 => false, _ => health < maxHealth,
		});
		if (useNametag)
		{
			RobloxHumanoid? distanceSource = humanoid?.RobloxDisplayDistanceTypeValue == 0
				? viewer?.Character?.FindChild<RobloxHumanoid>("Humanoid") ?? humanoid : humanoid;
			Vector3? observer = humanoid != null && viewer != null ? viewer.Position : world?.Environment.CurrentCamera?.Position;
			float distanceSquared = observer?.DistanceSquaredTo(GlobalPosition) ?? 0;
			float nameRadius = distanceSource?.NameDisplayDistance ?? Target?.NametagVisibleRadius ?? 0;
			float healthRadius = distanceSource?.HealthDisplayDistance ?? nameRadius;
			showName = nameRadius > 0 && distanceSquared <= nameRadius * nameRadius;
			showHealth &= healthRadius > 0 && distanceSquared <= healthRadius * healthRadius;
		}
		bool anyVisible = showName || showHealth;
		if (Visible != anyVisible) Visible = anyVisible;
		if (!anyVisible) return;
		string displayName = humanoid?.DisplayName ?? Target?.DisplayName ?? "";
		if (displayName.Length == 0) displayName = Target?.Name ?? humanoid?.Parent?.Name ?? "";
		if (_titleLabel.Text != displayName) _titleLabel.Text = displayName;
		if (_titleLabel.Visible != showName) _titleLabel.Visible = showName;
		if (_healthBar.Visible != showHealth) _healthBar.Visible = showHealth;
		if (_healthBar.MaxValue != maxHealth) _healthBar.MaxValue = maxHealth;
		if (_healthBar.Value != health) _healthBar.Value = health;
	}
}
