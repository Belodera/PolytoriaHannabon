// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Polytoria.Datamodel.Resources;

[Abstract]
public partial class BaseAsset : NetworkedObject
{
	private const int DeleteTimeoutSec = 60;
	public List<NetworkedObject> LinkedTo = [];
	private Dictionary<NetworkedObject, Action>? _deletedHandlers;

	private static readonly List<Type> _allDerivedTypes = [];
	internal bool PendingDeletion = false;

	[Export]
	public int LinkCount = 0;

	private Timer? _timer;
	private Timer? _timerTreeEnteredOwner;
	private Timer? _timerTimeoutOwner;

	protected static void RegisterType<T>() where T : BaseAsset
	{
		_allDerivedTypes.Add(typeof(T));
	}

	public void LinkTo(NetworkedObject obj)
	{
		if (LinkedTo.Contains(obj)) return;

		InvalidateTimer();
		PendingDeletion = false;

		Root = obj.Root;
		LinkedTo.Add(obj);
		LinkCount++;

		Action deletedHandler = () => UnlinkFrom(obj);
		(_deletedHandlers ??= [])[obj] = deletedHandler;
		obj.Deleted += deletedHandler;

		if (Root != null && Root.Network != null)
		{
			if (Root.Network.IsServer || !ExistInNetwork)
			{
				Name = ClassName;
				NetworkParent = Root.Assets;
			}
		}

	}

	public void UnlinkFrom(NetworkedObject obj)
	{
		if (!LinkedTo.Remove(obj)) return;
		if (_deletedHandlers is { } handlers && handlers.Remove(obj, out Action? deletedHandler))
		{
			obj.Deleted -= deletedHandler;
			if (handlers.Count == 0) _deletedHandlers = null;
		}
		LinkCount = Math.Max(0, LinkCount - 1);
		Root = LinkedTo.Count > 0 ? LinkedTo[0].Root : obj.Root;
		if (LinkedTo.Count == 0)
		{
			PendingDeletion = true;

			InvalidateTimer();

			if ((_timer == null || !Node.IsInstanceValid(_timer)) && Node.IsInstanceValid(GDNode))
			{
				_timer = new();
				GDNode.AddChild(_timer, @internal: Node.InternalMode.Back);
				_timer.OneShot = true;
				_timer.Timeout += DeleteTimerTimeout;
				_timerTimeoutOwner = _timer;
				ArmPendingDeletionTimer();
			}
		}
	}

	internal void ArmPendingDeletionTimer()
	{
		Timer? timer = _timer;
		if (timer == null || !Node.IsInstanceValid(timer)) return;
		if (!ReferenceEquals(_timerTreeEnteredOwner, timer))
		{
			timer.TreeEntered += StartPendingDeletionTimer;
			_timerTreeEnteredOwner = timer;
		}
		StartPendingDeletionTimer();
	}

	private void StartPendingDeletionTimer()
	{
		Timer? timer = _timer;
		if (timer == null || !Node.IsInstanceValid(timer) || !timer.IsInsideTree()) return;
		if (ReferenceEquals(_timerTreeEnteredOwner, timer))
		{
			timer.TreeEntered -= StartPendingDeletionTimer;
			_timerTreeEnteredOwner = null;
		}
		if (PendingDeletion) timer.Start(DeleteTimeoutSec);
	}

	private void InvalidateTimer()
	{
		Timer? timer = _timer;
		_timer = null;
		if (timer != null && Node.IsInstanceValid(timer))
		{
			timer.Stop();
		}
		if (ReferenceEquals(_timerTreeEnteredOwner, timer))
		{
			if (timer != null && Node.IsInstanceValid(timer)) timer.TreeEntered -= StartPendingDeletionTimer;
			_timerTreeEnteredOwner = null;
		}
		if (ReferenceEquals(_timerTimeoutOwner, timer))
		{
			if (timer != null && Node.IsInstanceValid(timer)) timer.Timeout -= DeleteTimerTimeout;
			_timerTimeoutOwner = null;
		}
		if (timer != null && Node.IsInstanceValid(timer)) timer.QueueFree();
	}

	public override void PreDelete()
	{
		InvalidateTimer();
		if (_deletedHandlers is { } handlers)
		{
			foreach ((NetworkedObject linkedObject, Action deletedHandler) in handlers)
				linkedObject.Deleted -= deletedHandler;
			_deletedHandlers = null;
		}
		LinkedTo.Clear();
		LinkCount = 0;
		base.PreDelete();
	}

	private void DeleteTimerTimeout()
	{
		if (PendingDeletion)
			Delete();
	}

	public static IReadOnlyList<Type> GetAllDerivedTypesOf(Type baseType)
	{
		if (!typeof(BaseAsset).IsAssignableFrom(baseType))
			throw new ArgumentException("Type must inherit from BaseAsset", nameof(baseType));

		return [.. _allDerivedTypes.Where(t => baseType.IsAssignableFrom(t))];
	}
}
