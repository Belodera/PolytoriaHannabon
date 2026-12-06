// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Team : Instance
{
	private string _displayName = "";
	private Color _color = new(1, 0, 0);
	private bool _autoAssignable = true;
	private bool _autoColorCharacters = true;
	private int _score;

	[Editable, ScriptLegacyProperty("TeamColor")]
	public RobloxBrickColor RobloxTeamColor { get => RobloxBrickColor.FromColor(Color); set => Color = value.ColorValue; }
	[Editable] public int RobloxTeamColorNumber { get => RobloxTeamColor.Number; set => RobloxTeamColor = RobloxBrickColor.New(value); }

	[Editable, ScriptLegacyProperty("AutoAssignable")]
	public bool RobloxAutoAssignable { get => _autoAssignable; set { _autoAssignable = value; OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("AutoColorCharacters")]
	public bool RobloxAutoColorCharacters { get => _autoColorCharacters; set { _autoColorCharacters = value; OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("Score")]
	public int RobloxScore { get => _score; set { _score = value; OnPropertyChanged(); } }

	[Editable, ScriptProperty, DefaultValue("")]
	public string DisplayName
	{
		get => _displayName;
		set
		{
			_displayName = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color Color
	{
		get => _color;
		set
		{
			_color = value;
			OnPropertyChanged();
		}
	}

	[ScriptMethod]
	public string GetDisplayName()
	{
		return _displayName == string.Empty ? Name : _displayName;
	}

	[ScriptMethod]
	public Player[] GetPlayers()
	{
		if (Root?.Players is not { } players) return [];
		List<Player> plr = [];
		foreach (var item in players.GetPlayers())
		{
			if (item.Team == this && !item.RobloxNeutral)
			{
				plr.Add(item);
			}
		}
		return [.. plr];
	}
}
