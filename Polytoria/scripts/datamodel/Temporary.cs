// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using System;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Static, ExplorerExclude, SaveIgnore]
public sealed partial class Temporary : ServerHidden
{
	private const int MaximumItems = 1000;
	private int _robloxMaxItems = MaximumItems;
	private long _nextOrder;
	private readonly Dictionary<Instance, PendingItem> _pending = new(ReferenceEqualityComparer.Instance);
	private readonly LinkedList<PendingItem> _insertionOrder = new();
	private readonly SortedSet<PendingItem> _deadlines = new(Comparer<PendingItem>.Create((a, b) =>
	{
		int byDeadline = a.Deadline.CompareTo(b.Deadline);
		return byDeadline != 0 ? byDeadline : a.Order.CompareTo(b.Order);
	}));

	private sealed class PendingItem(Instance instance, double deadline, long order)
	{
		internal readonly Instance Instance = instance;
		internal double Deadline = deadline;
		internal readonly long Order = order;
		internal LinkedListNode<PendingItem> Node = null!;
		internal Action OnDestroying = null!;
	}

	[Editable, ScriptLegacyProperty("MaxItems")]
	public int RobloxMaxItems
	{
		get => _robloxMaxItems;
		set
		{
			_robloxMaxItems = Math.Clamp(value, 0, MaximumItems);
			EnforceCapacity();
			OnPropertyChanged();
		}
	}

	[ScriptLegacyMethod("AddItem")]
	public void RobloxAddItem(Instance item, float lifetime = 10)
	{
		ArgumentNullException.ThrowIfNull(item);
		if (!float.IsFinite(lifetime)) throw new ArgumentOutOfRangeException(nameof(lifetime), "Debris lifetime must be finite.");
		if (item.IsDeleted) return;
		if (item is Player || item.GetType().IsDefined(typeof(StaticAttribute), false)
			|| item.GetType().IsDefined(typeof(InternalAttribute), false))
			throw new ArgumentException("Debris requires a destroyable instance.", nameof(item));
		if (lifetime <= 0)
		{
			item.DeleteNow();
			return;
		}

		double deadline = Godot.Time.GetTicksUsec() + lifetime * 1_000_000.0;
		if (_pending.TryGetValue(item, out var existing))
		{
			if (deadline >= existing.Deadline) return;
			_deadlines.Remove(existing);
			existing.Deadline = deadline;
			_deadlines.Add(existing);
			return;
		}

		var pending = new PendingItem(item, deadline, _nextOrder++);
		pending.OnDestroying = () => RemovePending(pending);
		pending.Node = _insertionOrder.AddLast(pending);
		_pending.Add(item, pending);
		_deadlines.Add(pending);
		item.Destroying.Connect(pending.OnDestroying);
		SetProcess(true);
		EnforceCapacity();
	}

	public override void Process(double delta)
	{
		base.Process(delta);
		double now = Godot.Time.GetTicksUsec();
		while (_deadlines.Min is { } pending && pending.Deadline <= now)
			DestroyPending(pending);
	}

	public override void PreDelete()
	{
		while (_insertionOrder.First is { } node) RemovePending(node.Value);
		base.PreDelete();
	}

	private void EnforceCapacity()
	{
		while (_insertionOrder.Count > _robloxMaxItems)
			DestroyPending(_insertionOrder.First!.Value);
	}

	private void DestroyPending(PendingItem pending)
	{
		RemovePending(pending);
		pending.Instance.DeleteNow();
	}

	private void RemovePending(PendingItem pending)
	{
		if (!_pending.Remove(pending.Instance)) return;
		_deadlines.Remove(pending);
		_insertionOrder.Remove(pending.Node);
		pending.Instance.Destroying.Disconnect(pending.OnDestroying);
		if (_pending.Count == 0) SetProcess(false);
	}
}
