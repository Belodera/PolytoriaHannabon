// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Scripting;
using System;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Static("Stats")]
public sealed partial class Stats : Instance
{
	private readonly Dictionary<Stat, Action> _statCallbacks = [];
	private bool _retiring;

	public PTSignal<Stat> StatAdded { get; private set; } = new();
	public PTSignal<Stat> StatRemoved { get; private set; } = new();
	public PTSignal<Stat> StatPropertyChanged { get; private set; } = new();

	public override void Init()
	{
		ChildAdded.Connect(OnChildAdded);
		ChildRemoved.Connect(OnChildRemoved);
		base.Init();
	}

	[ScriptMethod]
	public Stat[] GetStats()
	{
		List<Stat> stats = [];

		foreach (Instance item in GetChildren())
		{
			if (item is Stat s)
			{
				stats.Add(s);
			}
		}

		return [.. stats];
	}

	[ScriptMethod]
	public Stat[] GetVisibleStats()
	{
		List<Stat> stats = [];

		foreach (Instance item in GetChildren())
		{
			if (item is Stat { Visible: true } s)
			{
				stats.Add(s);
			}
		}

		return [.. stats];
	}

	private void OnChildAdded(Instance instance)
	{
		if (_retiring || instance is not Stat stat || !ReferenceEquals(stat.Parent, this)
			|| _statCallbacks.ContainsKey(stat)) return;

		Action callback = () => StatPropertyChanged.Invoke(stat);
		_statCallbacks.Add(stat, callback);
		bool registered = false;
		try
		{
			stat.PropertyChanged.Connect(callback);
			registered = true;
		}
		finally
		{
			if (!registered && _statCallbacks.TryGetValue(stat, out Action? failed) && failed == callback)
				_statCallbacks.Remove(stat);
			// Registration can synchronously publish Subscribed, whose listeners
			// may remove the child or retire this Stats before Connect returns.
			if (!_statCallbacks.TryGetValue(stat, out Action? current) || current != callback)
				stat.PropertyChanged.Disconnect(callback);
		}
		if (_statCallbacks.TryGetValue(stat, out Action? active) && active == callback)
			StatAdded.Invoke(stat);
	}

	private void OnChildRemoved(Instance instance)
	{
		if (!_retiring && instance is Stat stat && !Children.Contains(stat))
		{
			if (_statCallbacks.Remove(stat, out Action? callback))
				stat.PropertyChanged.Disconnect(callback);
			StatRemoved.Invoke(stat);
		}
	}

	public override void PreDelete()
	{
		if (_retiring) return;
		_retiring = true;
		var callbacks = new List<KeyValuePair<Stat, Action>>(_statCallbacks);
		_statCallbacks.Clear();
		List<Exception>? failures = null;
		void Cleanup(Action cleanup)
		{
			try { cleanup(); }
			catch (Exception error) { (failures ??= []).Add(error); }
		}
		Cleanup(() => ChildAdded.Disconnect(OnChildAdded));
		Cleanup(() => ChildRemoved.Disconnect(OnChildRemoved));
		foreach (var (stat, callback) in callbacks)
			Cleanup(() => stat.PropertyChanged.Disconnect(callback));
		Cleanup(base.PreDelete);
		if (failures != null) throw new AggregateException("Stats signal cleanup failed", failures);
	}
}
