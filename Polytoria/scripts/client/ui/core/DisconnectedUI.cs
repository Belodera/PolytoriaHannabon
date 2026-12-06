// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Client.UI;
using Polytoria.Datamodel.Services;

namespace Polytoria.Client.UI.Core;

public partial class DisconnectedUI : CanvasLayer
{
	[Export] private AnimationPlayer _animPlay = null!;
	[Export] private Label _titleLabel = null!;
	[Export] private Label _reasonLabel = null!;
	[Export] private Label _codeLabel = null!;
	[Export] private Button _quitButton = null!;
	private PanelContainer _panel = null!;
	private Viewport? _layoutViewport;

	private ClientEntry _entry = null!;

	public override void _Ready()
	{
		if (GetNodeOrNull("../") is not ClientEntry)
		{
			QueueFree();
			return;
		}
		_entry = GetNode<ClientEntry>("../");
		_panel = GetNode<PanelContainer>("ColorRect/Pivot/Panel");
		_layoutViewport = GetViewport();
		_layoutViewport.SizeChanged += SyncPanelToViewport;
		SyncPanelToViewport();

		Visible = false;
		_entry.NetworkEssentialsReady += OnNetworkEssentialsReady;
		_quitButton.Pressed += _entry.LeaveGame;
	}

	public override void _ExitTree()
	{
		if (_layoutViewport != null && GodotObject.IsInstanceValid(_layoutViewport))
			_layoutViewport.SizeChanged -= SyncPanelToViewport;
		_layoutViewport = null;
		base._ExitTree();
	}

	private void SyncPanelToViewport()
	{
		if (!GodotObject.IsInstanceValid(_panel) || !IsInsideTree()) return;
		Vector2 availableSize = UIViewportMath.GetUsableSize(GetViewport().GetVisibleRect().Size);
		float panelWidth = Mathf.Min(540f, availableSize.X);
		float panelHeight = Mathf.Min(300f, availableSize.Y);
		_panel.OffsetLeft = -panelWidth * 0.5f;
		_panel.OffsetRight = panelWidth * 0.5f;
		_panel.OffsetTop = -panelHeight * 0.5f;
		_panel.OffsetBottom = panelHeight * 0.5f;
	}

	private void OnNetworkEssentialsReady()
	{
		_entry.NetworkService.ClientDisconnected += OnClientDisconnected;
	}

	private void OnClientDisconnected(string reason, NetworkService.DisconnectionCodeEnum code)
	{
		Input.MouseMode = Input.MouseModeEnum.Visible;
		_reasonLabel.Text = reason;
		_codeLabel.Text = "Code: " + code;
		_animPlay.Play("appear");
	}
}
