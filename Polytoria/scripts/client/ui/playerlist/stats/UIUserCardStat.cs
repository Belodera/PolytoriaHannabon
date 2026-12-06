// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel;
using System;

namespace Polytoria.Client.UI.Playerlist.Stats;

public partial class UIUserCardStat : Node
{
	[Export] private Label _nameLabel = null!;
	[Export] private Label _valueLabel = null!;

	public UIUserCard Root = null!;
	public Stat TargetStat = null!;
	private Player _targetPlayer = null!;
	private Action _statPropertyChanged = null!;

	public override void _Ready()
	{
		_targetPlayer = UIUserCard.TargetPlayer;
		_nameLabel.Text = TargetStat.GetDisplayName();
		_valueLabel.Text = TargetStat.GetDisplayValue(_targetPlayer);
		_targetPlayer.StatChanged.Connect(OnPlayerStatChanged);

		_statPropertyChanged = () =>
		{
			if (!GodotObject.IsInstanceValid(this) || !IsInsideTree()) return;
			_nameLabel.Text = TargetStat.GetDisplayName();
		};
		TargetStat.PropertyChanged.Connect(_statPropertyChanged);
	}

	public override void _ExitTree()
	{
		if (_targetPlayer != null)
			_targetPlayer.StatChanged.Disconnect(OnPlayerStatChanged);
		if (TargetStat != null && _statPropertyChanged != null)
			TargetStat.PropertyChanged.Disconnect(_statPropertyChanged);
		base._ExitTree();
	}

	private void OnPlayerStatChanged(Stat k, object? _)
	{
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree() || k != TargetStat) return;
		_nameLabel.Text = TargetStat.GetDisplayName();
		_valueLabel.Text = TargetStat.GetDisplayValue(_targetPlayer);
	}
}
