// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Polytoria.Client.UI;

public partial class UIInventory : Control
{
	public const int MaximumToolSlot = 6;
	private Inventory _inventory = null!;
	private Player _localplr = null!;
	private Control _layout = null!;
	private Control _backpackRoot = null!;
	private Control _backpackPanel = null!;
	private Viewport? _layoutViewport;
	private readonly Dictionary<Tool, UIToolItem> _tools = [];
	private readonly Dictionary<Tool, CancellationTokenSource> _pendingToolRemovals = [];
	private readonly List<Tool?> _toolSlot = [];
	private readonly List<Tool?> _backpackSlot = [];
	private UIToolAddItem _addSlotItemBtn = null!;

	[Export] private Control _backpackFlowContainer = null!;
	[Export] private Control _backpackNoneView = null!;
	[Export] private AnimationPlayer _backpackAnim = null!;

	public CoreUIRoot CoreUI = null!;
	public bool IsBackpackOpened = false;
	public int CurrentSlotIndex = -1;

	public override void _Ready()
	{
		_localplr = World.Current!.Players.LocalPlayer;
		_inventory = _localplr.Inventory;
		_layout = GetNode<Control>("Layout");
		_backpackRoot = GetNode<Control>("Backpack");
		_backpackPanel = GetNode<Control>("Backpack/Pivot/BackpackPanel");
		_inventory.ChildAdded.Connect(OnChildEnterInventory);
		_inventory.ChildRemoved.Connect(OnChildExitInventory);
		_localplr.ChildAdded.Connect(OnChildEnterInventory);
		_localplr.ChildRemoved.Connect(OnChildExitInventory);
		_layoutViewport = GetViewport();
		_layoutViewport.SizeChanged += OnViewportSizeChanged;

		PackedScene packed = GD.Load<PackedScene>("res://scenes/client/ui/inventory/slot_add_item.tscn");
		_addSlotItemBtn = packed.Instantiate<UIToolAddItem>();
		_addSlotItemBtn.Root = this;
		_layout.AddChild(_addSlotItemBtn, false, InternalMode.Back);
		_addSlotItemBtn.Visible = false;

		foreach (Instance item in _inventory.GetChildren())
		{
			OnChildEnterInventory(item);
		}
		OnViewportSizeChanged();
	}

	public override void _ExitTree()
	{
		if (_inventory != null && !_inventory.IsDeleted)
		{
			_inventory.ChildAdded.Disconnect(OnChildEnterInventory);
			_inventory.ChildRemoved.Disconnect(OnChildExitInventory);
		}
		if (_localplr != null && !_localplr.IsDeleted)
		{
			_localplr.ChildAdded.Disconnect(OnChildEnterInventory);
			_localplr.ChildRemoved.Disconnect(OnChildExitInventory);
		}
		if (_layoutViewport != null && GodotObject.IsInstanceValid(_layoutViewport))
			_layoutViewport.SizeChanged -= OnViewportSizeChanged;
		_layoutViewport = null;
		foreach (CancellationTokenSource removal in _pendingToolRemovals.Values)
			removal.Cancel();
		_pendingToolRemovals.Clear();
		base._ExitTree();
	}

	private void SyncHotbarScale()
	{
		if (!GodotObject.IsInstanceValid(_layout) || !IsInsideTree()) return;
		float hotbarWidth = _layout.GetCombinedMinimumSize().X;
		if (hotbarWidth <= 0) return;
		float availableWidth = UIViewportMath.GetUsableSize(GetViewportRect().Size).X;
		float scale = Mathf.Min(1f, availableWidth / hotbarWidth);
		_layout.PivotOffset = _layout.GetCombinedMinimumSize() * 0.5f;
		_layout.Scale = Vector2.One * scale;
	}

	private void OnViewportSizeChanged()
	{
		SyncHotbarScale();
		SyncBackpackBounds();
	}

	private void SyncBackpackBounds()
	{
		if (!GodotObject.IsInstanceValid(_backpackPanel) || !IsInsideTree()) return;

		Vector2 viewportSize = GetViewportRect().Size;
		Vector2 availableSize = UIViewportMath.GetUsableSize(viewportSize);
		Vector2 panelSize = UIViewportMath.FitInside(new Vector2(380f, 187f), availableSize);
		float safeInsetY = viewportSize.Y * UIViewportMath.SafeInsetFraction;
		float maximumBottomGap = Mathf.Max(safeInsetY, viewportSize.Y - panelSize.Y - safeInsetY);
		float bottomGap = Mathf.Clamp(172f, safeInsetY, maximumBottomGap);

		_backpackRoot.OffsetTop = -bottomGap;
		_backpackRoot.OffsetBottom = -bottomGap;
		_backpackPanel.OffsetLeft = -panelSize.X * 0.5f;
		_backpackPanel.OffsetRight = panelSize.X * 0.5f;
		_backpackPanel.OffsetTop = -panelSize.Y;
		_backpackPanel.OffsetBottom = 0f;
	}

	public void ToggleBackpack()
	{
		if (!CoreUI.Service.UseBackpack) return;
		if (IsBackpackOpened)
		{
			CloseBackpack();
		}
		else
		{
			OpenBackpack();
		}
	}

	public void OpenBackpack()
	{
		if (IsBackpackOpened || !CoreUI.Service.UseBackpack) return;
		IsBackpackOpened = true;
		_backpackAnim.Stop();
		_backpackAnim.Play("appear");
	}

	public void CloseBackpack()
	{
		if (!IsBackpackOpened) return;
		IsBackpackOpened = false;
		_backpackAnim.Stop();
		_backpackAnim.Play("disappear");
	}

	private void OnChildEnterInventory(Instance child)
	{
		if (child is Tool tool)
		{
			CancelPendingToolRemoval(tool);
			AddTool(tool);
		}
	}

	private void OnChildExitInventory(Instance child)
	{
		if (child is Tool tool)
		{
			if (IsToolRetainedForPlayer(tool, _localplr))
			{
				CancelPendingToolRemoval(tool);
				return;
			}
			RemoveTool(tool);
		}
	}

	private void AddTool(Tool tool)
	{
		if (_tools.ContainsKey(tool)) { return; }

		AddNewToolInSlot(tool);
	}

	internal void OnToolOwnershipChanged(Tool tool)
	{
		if (!GodotObject.IsInstanceValid(this) || !IsInsideTree() || tool.IsDeleted) return;
		if (IsToolRetainedForPlayer(tool, _localplr))
		{
			CancelPendingToolRemoval(tool);
			return;
		}

		// A held legacy tool lives under Character, outside both Inventory and
		// Player. When Holder clears for a drop, let RemoveTool observe its next
		// parent transition and remove only if it actually leaves this player.
		RemoveTool(tool);
	}

	internal static bool IsToolRetainedForPlayer(Tool tool, Player player)
		=> !tool.IsDeleted && (tool.Holder == player
			|| ReferenceEquals(tool.Parent, player)
			|| ReferenceEquals(tool.Parent, player.Inventory));

	internal void StartDragFrom(UIToolItem item)
	{
		if (item.IsInBackpack && _toolSlot.Count < MaximumToolSlot)
		{
			_addSlotItemBtn.Visible = true;
		}
	}

	public override async void _Input(InputEvent @event)
	{
		if (!Visible) return;
		if (@event.IsEcho()) return;
		if (_addSlotItemBtn.Visible && @event is InputEventMouseButton btn)
		{
			if (btn.IsReleased() && btn.ButtonIndex == MouseButton.Left)
			{
				// Wait for frame to let add slot recieve any item drop
				await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				if (!GodotObject.IsInstanceValid(this) || !IsInsideTree()
					|| !GodotObject.IsInstanceValid(_addSlotItemBtn)) return;
				_addSlotItemBtn.Visible = false;
			}
		}
		base._Input(@event);
		if (!CoreUIRoot.Singleton.Root.Input.IsGameFocused) return;
		if (@event.IsActionPressed("equip_tool_cycle_left"))
		{
			int i = CurrentSlotIndex - 1;
			if (CurrentSlotIndex == -1)
			{
				i = _toolSlot.Count - 1;
			}
			EquipSlot(i);
		}
		else if (@event.IsActionPressed("equip_tool_cycle_right"))
		{
			EquipSlot(CurrentSlotIndex + 1);
		}
	}

	public override void _UnhandledInput(InputEvent @event)
	{
		if (!Visible) return;
		if (@event.IsEcho()) return;
		if (@event.IsActionPressed("toggle_backpack"))
		{
			ToggleBackpack();
		}
		base._UnhandledInput(@event);
	}

	public override void _UnhandledKeyInput(InputEvent @event)
	{
		if (!Visible) return;
		if (@event.IsEcho()) return;
		if (@event is InputEventKey key)
		{
			if (!key.Pressed) { return; }
			string keyAsText = OS.GetKeycodeString(key.Keycode);
			if (int.TryParse(keyAsText, out int value))
			{
				int index = value - 1;
				EquipSlot(index);
			}
		}
		base._UnhandledKeyInput(@event);
	}

	private int? GetAvailableSlot()
	{
		for (int i = 0; i < _toolSlot.Count; i++)
		{
			if (_toolSlot[i] == null)
			{
				return i;
			}
		}
		return null;
	}

	private int? GetAvailableBackpackSlot()
	{
		for (int i = 0; i < _backpackSlot.Count; i++)
		{
			if (_backpackSlot[i] == null)
			{
				return i;
			}
		}
		return null;
	}

	public UIToolItem? GetToolItemFromTool(Tool tool)
	{
		if (_tools.TryGetValue(tool, out UIToolItem? UIToolItem))
		{
			return UIToolItem;
		}
		return null;
	}

	private UIToolItem CreateUIToolItem(Tool tool)
	{
		PackedScene packed = GD.Load<PackedScene>("res://scenes/client/ui/inventory/tool_item.tscn");
		UIToolItem item = packed.Instantiate<UIToolItem>();
		item.LinkedTool = tool;
		item.Root = this;
		item.Player = _localplr;
		return item;
	}

	public void PutToolInBackpack(Tool tool, int slot)
	{
		if (tool.Holder == _localplr)
		{
			// Unequip tool if holding right now
			_localplr.UnequipTool();
		}
		UIToolItem? item = GetToolItemFromTool(tool);
		if (item != null)
		{
			item.GetParent().RemoveChild(item);
		}
		else
		{
			item = CreateUIToolItem(tool);
		}

		_backpackFlowContainer.AddChild(item);
		_toolSlot.Remove(tool);
		_tools.TryAdd(tool, item);
		_backpackSlot.Insert(slot, tool);
		item.IsInBackpack = true;

		UpdateSlots();
	}

	public void AddNewToolInBackpack(Tool tool)
	{
		int? slot = GetAvailableBackpackSlot();
		slot ??= _backpackSlot.Count;
		PutToolInBackpack(tool, (int)slot);
	}

	public void AddNewToolInSlot(Tool tool)
	{
		int? slot = GetAvailableSlot();
		slot ??= _toolSlot.Count;
		PutToolInSlot(tool, (int)slot);
	}

	public void PutToolInSlot(Tool tool, int slot)
	{
		_toolSlot.Remove(tool);
		_backpackSlot.Remove(tool);

		_toolSlot.Insert(slot, tool);

		UIToolItem? item = GetToolItemFromTool(tool);
		if (item != null)
		{
			item.GetParent()?.RemoveChild(item);
		}
		else
		{
			item = CreateUIToolItem(tool);
			_tools[tool] = item;
		}

		item.IsInBackpack = false;
		item.Root = this;

		_layout.AddChild(item);
		item.ToolIndex = slot;

		if (_toolSlot.Count > MaximumToolSlot)
		{
			AddNewToolInBackpack(tool);
		}
		else
		{
			UpdateSlots();
		}

		if (tool.Holder == _localplr)
		{
			// Set active if holding
			item.SetPressedNoSignal(true);
		}
	}

	public Tool? GetToolFromNetworkID(string netID)
	{
		foreach (Tool tool in _tools.Keys)
		{
			if (tool.NetworkedObjectID == netID)
			{
				return tool;
			}
		}
		return null;
	}

	public void MoveToolSlot(UIToolItem fromItem, UIToolItem toItem)
	{
		int toIndex = toItem.ToolIndex;

		if (fromItem.IsInBackpack)
		{
			_backpackSlot.Remove(fromItem.LinkedTool);
		}
		else
		{
			_toolSlot.Remove(fromItem.LinkedTool);
		}

		if (toItem.IsInBackpack)
		{
			PutToolInBackpack(fromItem.LinkedTool, toIndex);
		}
		else
		{
			PutToolInSlot(fromItem.LinkedTool, toIndex);
		}

		// Update UI indexes for all tools
		UpdateSlots();
	}

	private void UpdateSlots()
	{
		for (int i = 0; i < _toolSlot.Count; i++)
		{
			Tool? tool = _toolSlot[i];
			if (tool != null && _tools.TryGetValue(tool, out UIToolItem? uiTool))
			{
				uiTool.ToolIndex = i;
				_layout.MoveChild(uiTool, i);
			}
		}

		for (int i = 0; i < _backpackSlot.Count; i++)
		{
			Tool? tool = _backpackSlot[i];
			if (tool != null && _tools.TryGetValue(tool, out UIToolItem? uiTool))
			{
				if (uiTool.IsInBackpack)
				{
					uiTool.ToolIndex = i;
					_backpackFlowContainer.MoveChild(uiTool, i);
				}
			}
		}

		_backpackNoneView.Visible = _backpackSlot.Count == 0;
		SyncHotbarScale();
	}

	private void RemoveTool(Tool tool)
	{
		if (IsToolRetainedForPlayer(tool, _localplr)) return;
		if (_pendingToolRemovals.TryGetValue(tool, out CancellationTokenSource? pending))
		{
			if (!pending.IsCancellationRequested) return;
			_pendingToolRemovals.Remove(tool);
		}

		var cancellation = new CancellationTokenSource();
		_pendingToolRemovals.Add(tool, cancellation);
		_ = RemoveToolAsync(tool, cancellation);
	}

	private void CancelPendingToolRemoval(Tool tool)
	{
		if (_pendingToolRemovals.TryGetValue(tool, out CancellationTokenSource? cancellation))
			cancellation.Cancel();
	}

	private async Task RemoveToolAsync(Tool tool, CancellationTokenSource cancellation)
	{
		CancellationToken token = cancellation.Token;
		try
		{
		// Wait for tool to enter another tree first
			if (!tool.IsDeleted)
			{
				TaskCompletionSource<bool> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
				TaskCompletionSource<bool> deleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
				TaskCompletionSource<bool> canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
				void OnEntered() => entered.TrySetResult(true);
				void OnDeleted() => deleted.TrySetResult(true);
				using CancellationTokenRegistration registration = token.Register(() => canceled.TrySetResult(true));
				tool.TreeEntered.Connect(OnEntered);
				tool.Deleted += OnDeleted;
				try
				{
					// Deletion or reownership can race with the subscriptions above.
					if (!tool.IsDeleted && !token.IsCancellationRequested)
						await Task.WhenAny(entered.Task, deleted.Task, canceled.Task);
				}
				finally
				{
					tool.TreeEntered.Disconnect(OnEntered);
					tool.Deleted -= OnDeleted;
				}
			}
			if (token.IsCancellationRequested || !GodotObject.IsInstanceValid(this) || !IsInsideTree()) return;

			// Equipped legacy tools are parented to Character, but remain in their
			// hotbar slot. Dropped/transferred tools have neither this holder nor an
			// inventory parent and are removed after their parent transition settles.
			if (IsToolRetainedForPlayer(tool, _localplr)) return;

			if (_tools.TryGetValue(tool, out UIToolItem? toolItem))
			{
				_tools.Remove(tool);
				int slot = _toolSlot.FindIndex(item => item == tool);
				if (slot != -1)
				{
					_toolSlot.RemoveAt(slot);
				}
				toolItem.QueueFree();
				UpdateSlots();
			}
		}
		finally
		{
			if (_pendingToolRemovals.TryGetValue(tool, out CancellationTokenSource? current)
				&& ReferenceEquals(current, cancellation))
				_pendingToolRemovals.Remove(tool);
			cancellation.Dispose();
		}
	}

	private void EquipSlot(int index)
	{
		Tool? oldTool = _localplr.HoldingTool;
		if (_localplr.HoldingTool != null)
		{
			CurrentSlotIndex = -1;
			_localplr.UnequipTool();
		}
		if (index < 0 || index >= _toolSlot.Count) { return; }
		if (_toolSlot[index] != null)
		{
			Tool tool = _toolSlot[index]!;
			if (oldTool == tool) return;
			CurrentSlotIndex = index;
			_localplr.EquipTool(tool);
		}
	}
}
