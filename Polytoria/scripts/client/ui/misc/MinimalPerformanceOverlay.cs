// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel;
using Polytoria.Client.Settings;

namespace Polytoria.Client.UI;

public partial class MinimalPerformanceOverlay : Control
{
	private Label _fpsLabel = null!;
	private Label _pingLabel = null!;


	public override void _Ready()
	{
		_fpsLabel = GetNode<Label>("FPS/Layout/Label");
		_pingLabel = GetNode<Label>("Ping/Layout/Label");
		Visible = false;
		MainUpdateLoop();
	}

	private void UpdateVisible()
	{
		bool visible = ClientSettingsService.Instance.Get<OverlayMode>(ClientSettingKeys.Overlay.PerformanceOverlayMode) >= OverlayMode.Minimal;
		if (Visible != visible)
			Visible = visible;
	}

	private void UpdateAll()
	{
		string fps = Engine.GetFramesPerSecond().ToString();
		if (_fpsLabel.Text != fps)
			_fpsLabel.Text = fps;

		Player? localPlayer = CoreUIRoot.Singleton.Root.Players.LocalPlayer;
		string ping = localPlayer?.NetworkPing.ToString() ?? "—";
		if (_pingLabel.Text != ping)
			_pingLabel.Text = ping;
	}

	private async void MainUpdateLoop()
	{
		UpdateAll();
		UpdateVisible();
		await ToSignal(GetTree().CreateTimer(1), SceneTreeTimer.SignalName.Timeout);
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree()) return;
		MainUpdateLoop();
	}
}
