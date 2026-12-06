// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel;

namespace Polytoria.Client.UI;

public partial class SpatialUIBase : Sprite3D
{
	private double _visibilityRefreshIn;

	public override void _Process(double delta)
	{
		_visibilityRefreshIn -= delta;
		if (_visibilityRefreshIn > 0) return;
		_visibilityRefreshIn = 0.1;
		if (World.Current == null) { if (Visible) Visible = false; return; }
		Camera? cam = World.Current!.Environment.CurrentCamera;

		if (cam != null)
		{
			float radius = World.Current.CoreUI.ChatBubbleRenderDistance;
			bool visible = radius > 0 && cam.Position.DistanceSquaredTo(GlobalPosition) < radius * radius;
			if (Visible != visible) Visible = visible;
		}
	}
}
