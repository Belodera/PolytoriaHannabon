// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using System;
using System.Threading;

namespace Polytoria.Mobile.UI;

public partial class MobileLoadingScreen : Node
{
	private AnimationPlayer _animPlay = null!;
	private int _activeScreens;

	public override void _Ready()
	{
		_animPlay = GetNode<AnimationPlayer>("AnimPlay");
		base._Ready();
	}

	public void ShowScreen()
	{
		if (_activeScreens++ == 0 && GodotObject.IsInstanceValid(_animPlay))
			_animPlay.Play("appear");
	}

	public void HideScreen()
	{
		if (_activeScreens == 0) return;
		if (--_activeScreens == 0 && GodotObject.IsInstanceValid(_animPlay))
			_animPlay.Play("disappear");
	}

	public IDisposable AcquireScreen()
	{
		ShowScreen();
		return new ScreenLease(this);
	}

	private sealed class ScreenLease(MobileLoadingScreen owner) : IDisposable
	{
		private MobileLoadingScreen? _owner = owner;

		public void Dispose()
		{
			MobileLoadingScreen? current = Interlocked.Exchange(ref _owner, null);
			if (current != null && GodotObject.IsInstanceValid(current))
				current.HideScreen();
		}
	}
}
