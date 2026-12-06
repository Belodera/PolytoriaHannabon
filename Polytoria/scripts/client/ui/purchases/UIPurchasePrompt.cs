// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Client.UI;
using Polytoria.Datamodel.Resources;
using Polytoria.Schemas.API;
using Polytoria.Shared;
using System;
using System.Threading.Tasks;

namespace Polytoria.Client.UI.Purchases;

public partial class UIPurchasePrompt : Control
{
	private const float PurchaseDelaySec = 1.25f;
	private const float PurchaseHoldSec = 1.5f;
	private const float PurchaseHoldReleaseSec = 0.15f;

	[Export] private Label _purchaseText = null!;
	[Export] private Label _priceLabel = null!;
	[Export] private Button _purchaseButton = null!;
	[Export] private Control _purchaseHoldFill = null!;
	[Export] private Control _purchaseHoldDarken = null!;
	[Export] private Button _cancelButton = null!;
	[Export] private TextureRect _iconRect = null!;
	[Export] private AnimationPlayer _animPlay = null!;
	private Control _panelPivot = null!;
	private PanelContainer _promptPanel = null!;
	private HBoxContainer _contentLayout = null!;
	private Control _iconContainer = null!;
	private VBoxContainer _detailsColumn = null!;
	private Viewport? _layoutViewport;
	private PTImageAsset? _iconImg;
	private Tween? _holdTween;
	private bool _purchaseTriggered;
	private int _operationGeneration;

	public event Action<bool>? Requested;

	public CoreUIRoot CoreUI = null!;

	public override void _Ready()
	{
		_purchaseButton.ButtonDown += OnPurchaseHoldStart;
		_purchaseButton.ButtonUp += OnPurchaseHoldEnd;
		_cancelButton.Pressed += OnCancel;
		_panelPivot = GetNode<Control>("Pivot/Pivot");
		_promptPanel = GetNode<PanelContainer>("Pivot/Pivot/Panel");
		_contentLayout = GetNode<HBoxContainer>("Pivot/Pivot/Panel/Layout");
		_iconContainer = GetNode<Control>("Pivot/Pivot/Panel/Layout/Icon");
		_detailsColumn = GetNode<VBoxContainer>("Pivot/Pivot/Panel/Layout/Layout");
		_layoutViewport = GetViewport();
		_layoutViewport.SizeChanged += SyncPromptLayout;
		SyncPromptLayout();
		base._Ready();
	}

	public override void _ExitTree()
	{
		_operationGeneration++;
		_holdTween?.Kill();
		_iconImg?.ResourceLoaded -= OnIconImgLoaded;
		if (_layoutViewport != null && GodotObject.IsInstanceValid(_layoutViewport))
			_layoutViewport.SizeChanged -= SyncPromptLayout;
		_layoutViewport = null;
		base._ExitTree();
	}

	private void SyncPromptLayout()
	{
		if (!GodotObject.IsInstanceValid(_promptPanel) || !IsInsideTree()) return;

		Vector2 availableSize = UIViewportMath.GetUsableSize(GetViewportRect().Size);
		bool compact = availableSize.X < 528f;
		float panelWidth = Mathf.Min(528f, availableSize.X);
		float panelHeight = Mathf.Min(compact ? 184f : 152f, availableSize.Y);
		_panelPivot.OffsetTop = 0f;
		_panelPivot.OffsetBottom = 0f;
		_promptPanel.OffsetLeft = -panelWidth * 0.5f;
		_promptPanel.OffsetRight = panelWidth * 0.5f;
		_promptPanel.OffsetTop = -panelHeight * 0.5f;
		_promptPanel.OffsetBottom = panelHeight * 0.5f;

		_iconContainer.Visible = !compact;
		_detailsColumn.CustomMinimumSize = new Vector2(compact ? 0f : 360f, 0f);
		_detailsColumn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
		_purchaseText.AutowrapMode = TextServer.AutowrapMode.WordSmart;
	}

	private void OnPurchaseHoldStart()
	{
		_purchaseTriggered = false;

		_holdTween?.Kill();
		_holdTween = CreateTween();
		_holdTween.SetParallel(true);
		_holdTween.TweenProperty(_purchaseHoldFill, "size:x", _purchaseButton.Size.X, PurchaseHoldSec)
			.From(0f);
		_holdTween.TweenProperty(_purchaseHoldDarken, "size:x", _purchaseButton.Size.X, PurchaseHoldSec)
			.From(0f);
		_holdTween.Chain().TweenCallback(Callable.From(OnPurchaseHoldCompleted));
	}

	private void OnPurchaseHoldEnd()
	{
		if (_purchaseTriggered)
			return;

		_holdTween?.Kill();
		_holdTween = CreateTween();
		_holdTween.SetParallel(true);
		_holdTween.TweenProperty(_purchaseHoldFill, "size:x", 0f, PurchaseHoldReleaseSec);
		_holdTween.TweenProperty(_purchaseHoldDarken, "size:x", 0f, PurchaseHoldReleaseSec);
	}

	private void OnPurchaseHoldCompleted()
	{
		_purchaseTriggered = true;
		Requested?.Invoke(true);
		_purchaseButton.Disabled = true;
		_cancelButton.Disabled = true;
	}

	private void OnCancel()
	{
		Requested?.Invoke(false);
		Close();
	}

	public async Task Prompt(APIStoreItem item)
	{
		int generation = ++_operationGeneration;
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree())
			return;

		_purchaseText.Text = $"Would you like to buy {item.Name}?";
		_priceLabel.Text = item.Price!.Value.ToString();

		// Reset button state
		_holdTween?.Kill();
		_purchaseTriggered = false;
		_purchaseHoldFill.Size = new Vector2(0f, _purchaseHoldFill.Size.Y);
		_purchaseHoldDarken.Size = new Vector2(0f, _purchaseHoldDarken.Size.Y);
		_cancelButton.Disabled = false;
		_purchaseButton.Disabled = true;
		_purchaseButton.GrabFocus();

		_iconImg?.ResourceLoaded -= OnIconImgLoaded;
		_iconImg?.Delete();

		_iconRect.Texture = null;

		_iconImg = new();
		_iconImg.ResourceLoaded += OnIconImgLoaded;
		_iconImg.ImageType = ImageTypeEnum.AssetThumbnail;
		_iconImg.ImageID = (uint)item.Id;
		_iconImg.LoadResource();

		_animPlay.Play("RESET");
		await ToSignal(_animPlay, AnimationPlayer.SignalName.AnimationFinished);
		if (!IsPromptCurrent(generation)) return;
		_animPlay.Play("appear");

		await Globals.Singleton.WaitAsync(PurchaseDelaySec);
		if (!IsPromptCurrent(generation)) return;
		_purchaseButton.Disabled = false;
	}

	public async void PlayPurchaseSuccess()
	{
		int generation = _operationGeneration;
		if (!IsPromptCurrent(generation)) return;
		_animPlay.Play("bought");
		await ToSignal(_animPlay, AnimationPlayer.SignalName.AnimationFinished);
		if (IsPromptCurrent(generation)) Close();
	}

	public void Close()
	{
		_operationGeneration++;
		_holdTween?.Kill();
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree()) return;
		_purchaseButton.Disabled = true;
		_animPlay.Play("disappear");
	}

	private void OnIconImgLoaded(Resource resource)
	{
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree() || !GodotObject.IsInstanceValid(_iconRect)) return;
		_iconRect.Texture = (Texture2D)resource;
	}

	private bool IsPromptCurrent(int generation) =>
		GodotObject.IsInstanceValid(this) && IsInsideTree() && generation == _operationGeneration;
}
