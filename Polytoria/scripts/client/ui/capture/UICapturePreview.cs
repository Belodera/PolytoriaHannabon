// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel.Services;

namespace Polytoria.Client.UI.Capture;

public partial class UICapturePreview : Control
{
	public CoreUIRoot CoreUI = null!;

	[Export] private TextureRect _pictureRect = null!;
	[Export] private Button _firstShareBtn = null!;
	[Export] private Button _saveBtn = null!;
	[Export] private Button _firstCloseBtn = null!;
	[Export] private Button _shareBtn = null!;
	[Export] private Button _cancelBtn = null!;
	[Export] private Control _captionWritePage = null!;
	[Export] private Control _firstMenuPage = null!;
	[Export] private TextEdit _captionTextEdit = null!;
	[Export] private AnimationPlayer _animPlay = null!;
	[Export] private AnimationPlayer _shareAnimPlay = null!;
	[Export] private Control _dialogPanel = null!;

	private CaptureService _capture = null!;
	private Viewport? _layoutViewport;
	private Vector2 _designSize;

	public override void _Ready()
	{
		_capture = CoreUI.Root.Capture;
		Visible = false;
		_cancelBtn.Pressed += Close;
		_firstCloseBtn.Pressed += Close;
		_saveBtn.Pressed += OnSaveBtnPressed;
		_firstShareBtn.Pressed += OnFirstShareBtnPressed;
		_shareBtn.Pressed += OnShareBtnPressed;
		_designSize = _dialogPanel.Size;
		_layoutViewport = GetViewport();
		_layoutViewport.SizeChanged += OnViewportSizeChanged;
		FitDialogToViewport();
		base._Ready();
	}

	public override void _ExitTree()
	{
		if (_layoutViewport is not null && GodotObject.IsInstanceValid(_layoutViewport))
			_layoutViewport.SizeChanged -= OnViewportSizeChanged;
		base._ExitTree();
	}

	private void OnViewportSizeChanged() => FitDialogToViewport();

	private void FitDialogToViewport()
	{
		if (!GodotObject.IsInstanceValid(_dialogPanel) || _designSize.X <= 0f || _designSize.Y <= 0f) return;

		Vector2 availableSize = UIViewportMath.GetUsableSize(GetViewportRect().Size);
		if (availableSize.X <= 0f || availableSize.Y <= 0f) return;

		float scale = Mathf.Min(1f, Mathf.Min(availableSize.X / _designSize.X, availableSize.Y / _designSize.Y));
		_dialogPanel.PivotOffset = _designSize / 2f;
		_dialogPanel.Scale = Vector2.One * scale;
	}

	private void OnShareBtnPressed()
	{
		Close();
		_capture.UploadCurrentPhoto(_captionTextEdit.Text);
	}

	private void OnFirstShareBtnPressed()
	{
		_shareAnimPlay.Play("share_appear");
		_firstMenuPage.Visible = false;
		_captionWritePage.Visible = true;
	}

	private void OnSaveBtnPressed()
	{
		_capture.SaveCurrentPhoto();
		_capture.OpenCurrentPhotoFile();
	}

	public void Open()
	{
		CoreUI.CoreUIActive = true;
		_captionTextEdit.Text = "";
		_firstMenuPage.Visible = true;
		_captionWritePage.Visible = false;
		_shareBtn.GrabFocus();
		_pictureRect.Texture = _capture.CurrentPhoto;
		_saveBtn.Visible = _capture.CurrentPhotoPath == null;
		_animPlay.Play("appear");
	}

	public void Close()
	{
		CoreUI.CoreUIActive = false;
		_animPlay.Play("disappear");
	}
}
