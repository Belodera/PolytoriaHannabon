// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel;

namespace Polytoria.Client.UI;

public partial class UIHealthbar : Control
{
	[Export] private ProgressBar _healthBar = null!;
	[Export] private ProgressBar _staminaBar = null!;
	[Export] private Label _healthLabel = null!;
	[Export] private TextureRect _heart = null!;
	[Export] private AnimationPlayer _staminaBarAnim = null!;
	public CoreUIRoot CoreUI = null!;

	private bool _staminaBarAppeared = false;
	private bool _hasHealthLabelValue;
	private float _lastHealthLabelValue;
	private bool _hasHealthRatio;
	private float _lastHealthRatio;

	private Color _healthFullColor;
	private Color _healthOutColor;

	public override void _EnterTree()
	{
		_healthFullColor = Color.FromHtml("#4fe883");
		_healthOutColor = Color.FromHtml("#DD5555");
		base._EnterTree();
	}

	public override void _Process(double delta)
	{
		if (CoreUI.Root.Players.LocalPlayer != null)
		{
			Player localplayer = CoreUI.Root.Players.LocalPlayer;
			float health = localplayer.Health;
			float maxHealth = localplayer.MaxHealth;
			float healthRatio = maxHealth > 0f ? Mathf.Clamp(health / maxHealth, 0f, 1f) : 0f;
			if (!_hasHealthRatio || healthRatio != _lastHealthRatio)
			{
				_hasHealthRatio = true;
				_lastHealthRatio = healthRatio;
				Color healthClr = _healthOutColor.Lerp(_healthFullColor, healthRatio);
				if (_heart.Modulate != healthClr) _heart.Modulate = healthClr;
				if (_healthBar.Modulate != healthClr) _healthBar.Modulate = healthClr;
			}

			if (_staminaBar.Visible != localplayer.UseStamina) _staminaBar.Visible = localplayer.UseStamina;
			if (_staminaBar.Value != localplayer.Stamina) _staminaBar.Value = localplayer.Stamina;
			if (_staminaBar.MaxValue != localplayer.MaxStamina) _staminaBar.MaxValue = localplayer.MaxStamina;

			if (_healthBar.Value != health) _healthBar.Value = health;
			if (_healthBar.MaxValue != maxHealth) _healthBar.MaxValue = maxHealth;

			// Hide/Show the stamina bar
			if (localplayer.Stamina == localplayer.MaxStamina || !localplayer.UseStamina)
			{
				if (_staminaBarAppeared)
				{
					_staminaBarAppeared = false;
					_staminaBarAnim.Play("disappear");
				}
			}
			else
			{
				if (!_staminaBarAppeared)
				{
					_staminaBarAppeared = true;
					_staminaBarAnim.Play("appear");
				}
			}

			float displayHealth = health <= -100 ? float.NegativeInfinity : Mathf.Round(health);
			if (!_hasHealthLabelValue || _lastHealthLabelValue != displayHealth)
			{
				_hasHealthLabelValue = true;
				_lastHealthLabelValue = displayHealth;
				_healthLabel.Text = health <= -100 ? "D:" : Mathf.Round(health).ToString();
			}
		}
	}
}
