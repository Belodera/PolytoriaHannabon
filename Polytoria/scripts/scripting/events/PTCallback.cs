// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Scripting.Luau;
using Polytoria.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Script = Polytoria.Datamodel.Script;

namespace Polytoria.Scripting;

public class PTCallback(Action<object?[]> target) : IDisposable, IScriptObject
{
	public Delegate? OriginalDelegate = null!;
	internal Action<object>? SingleAction;
	private static readonly Action<object?[]> EmptyAction = static _ => { };
	public Action<object?[]> TargetAction = target ?? throw new ArgumentNullException(nameof(target));
	public IScriptLanguageProvider LangProvider = null!;
	public Script? FromScript;
	internal Action? DisposeAction;
	internal int SignalOwners;
	private int _resourcesReleased;
	private PTSignal? _activeInvocationSignal;
	internal bool ResourcesReleased => Volatile.Read(ref _resourcesReleased) != 0;
	private bool _disposed = false;
	public bool Disposed => _disposed;

	public void Invoke(params object?[] args)
	{
		if (_disposed) return;
		PT.CallOnMainThread(() =>
		{
			if (!_disposed) TargetAction.Invoke(args);
		});
	}

	public void InvokeDirect(object?[] args, PTSignal? invocationSignal = null)
	{
		if (_disposed) return;
		if (PT.IsMainThread() || !Globals.GDAvailable)
		{
			PTSignal? previousSignal = _activeInvocationSignal;
			_activeInvocationSignal = invocationSignal is { TracksInvocations: true } ? invocationSignal : null;
			try { TargetAction.Invoke(args); }
			finally { _activeInvocationSignal = previousSignal; }
			return;
		}
		else
		{
			object?[] deferredArgs = args;
			PTSignal? deferredSignal = invocationSignal;
			PT.CallOnMainThread(() =>
			{
				PTSignal? previousSignal = _activeInvocationSignal;
				_activeInvocationSignal = deferredSignal is { TracksInvocations: true } ? deferredSignal : null;
				try { if (!_disposed) TargetAction.Invoke(deferredArgs); }
				finally { _activeInvocationSignal = previousSignal; }
			});
		}
	}

	internal void TrackInvocation(Task invocation)
	{
		_activeInvocationSignal?.TrackInvocation(invocation);
	}

	internal void InvokeOne(object? arg)
	{
		if (_disposed) return;

		if (PT.IsMainThread() || !Globals.GDAvailable)
		{
			if (SingleAction != null)
			{
				SingleAction(arg!);
				return;
			}

			TargetAction.Invoke([arg]);
			return;
		}

		else
		{
			object? deferredArg = arg;
			PT.CallOnMainThread(() =>
			{
				if (!_disposed) TargetAction.Invoke([deferredArg]);
			});
		}
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Call), HandlesLuaState]
	public int LuaCall(LuaState state)
	{
		if (_disposed) return 0;
		int top = state.GetTop();
		// __call receives the callback object at stack slot 1, then arguments.
		object?[] args = new object?[Math.Max(0, top - 1)];
		for (int i = 2; i <= top; i++)
		{
			args[i - 2] = LuauProvider.Singleton.LuaToObject(state, i, getAsFunction: true);
		}
		TargetAction.Invoke(args);

		return 0;
	}

	public void Dispose()
	{
		if (_disposed) return;
		_disposed = true;
		Exception? hookFailure = null;
		try { Interlocked.Exchange(ref DisposeAction, null)?.Invoke(); }
		catch (Exception error) { hookFailure = error; }
		TargetAction = EmptyAction;
		SingleAction = null;
		try { if (SignalOwners == 0) ReleaseProviderResources(); }
		catch (Exception error)
		{
			if (hookFailure != null) throw new AggregateException("Callback disposal failed", hookFailure, error);
			throw;
		}
		finally { GC.SuppressFinalize(this); }
		if (hookFailure != null) ExceptionDispatchInfo.Capture(hookFailure).Throw();
	}
	internal void ReleaseProviderResources()
	{
		if (Interlocked.Exchange(ref _resourcesReleased, 1) != 0) { ClearReleasedReferences(); return; }
		try { LangProvider?.FreePTCallback(this); }
		finally { ClearReleasedReferences(); }
	}
	private void ClearReleasedReferences()
	{
		TargetAction = EmptyAction;
		SingleAction = null;
		LangProvider = null!;
		// Live subscription keys remain available to normal unsubscription.
		if (SignalOwners == 0) { OriginalDelegate = null; FromScript = null; }
	}
}
