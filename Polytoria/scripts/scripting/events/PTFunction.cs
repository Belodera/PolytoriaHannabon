// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Scripting.Luau;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Script = Polytoria.Datamodel.Script;

namespace Polytoria.Scripting;

public class PTFunction(Func<object?[], Task<object?[]>> target) : IScriptObject, IDisposable
{
	public Func<object?[], Task<object?[]>> _targetAction = target;
	internal Action? ReleaseRoot;
	internal bool ForbidYield;
	internal async Task<object?[]> CallWithoutYield(object?[] args)
	{
		if (ForbidYield) throw new InvalidOperationException("Recursive non-yielding callback invocation.");
		ForbidYield = true;
		try { return await CallDirect(args); }
		finally { ForbidYield = false; }
	}
	private bool _disposed;
	public void Dispose() { if (_disposed) return; _disposed = true; System.Threading.Interlocked.Exchange(ref ReleaseRoot, null)?.Invoke(); GC.SuppressFinalize(this); }
	~PTFunction() { System.Threading.Interlocked.Exchange(ref ReleaseRoot, null)?.Invoke(); }
	public IScriptLanguageProvider LangProvider = null!;

	public async Task<object?[]> Call(params object?[]? args)
	{
		return await CallDirect(args ?? []);
	}

	public async Task<object?[]> CallDirect(object?[]? args)
	{
		if (_disposed) throw new ObjectDisposedException(nameof(PTFunction));
		return await _targetAction.Invoke(args ?? []);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Call), HandlesLuaState]
	public int LuaCall(LuaState state)
	{
		Script script = LuauProvider.GetScriptInstance(state);
		var provider = script.LanguageProvider as LuauProvider
			?? throw new InvalidOperationException("Function caller has no Luau provider.");
		LuaState? runState = script.LuauState;
		CancellationToken cancellation = LuauProvider.TaskCancellation(state, script);
		int top = state.GetTop();
		List<object?> argList = [];
		// __call has the function object at slot 1. Do not append top+1 nil.
		for (int i = 2; i <= top; i++)
		{
			argList.Add(provider.LuaToObject(state, i, getAsFunction: true));
		}
		object?[] args = [.. argList];
		TaskCompletionSource<int> tcs = new();
		LuauProvider.SetYieldTask(state, tcs.Task);

		Task<object?[]> execution;
		using (LuauProvider.EnterHostCall(script, cancellation)) execution = Call(args);
		_ = HandleCallAsync(state, execution, tcs, script, provider, runState, cancellation);

		return state.Yield(1);
	}

	private async Task HandleCallAsync(LuaState state, Task<object?[]> execution, TaskCompletionSource<int> tcs, Script script, LuauProvider provider, LuaState? runState, CancellationToken cancellation)
	{
		bool CallerIsCurrent() => script.ShouldContinue && ReferenceEquals(script.LuauState, runState)
			&& state.IsCastellaValid && !state.IsThreadReset();
		// Start native work before yielding; marshal results after lua_yield.
		await Task.Yield();
		try
		{
			object?[] results = await execution.WaitAsync(cancellation);
			if (!CallerIsCurrent())
			{
				tcs.TrySetResult(0);
				return;
			}
			foreach (object? item in results)
			{
				provider.PushValueToLua(state, item);
			}
			tcs.TrySetResult(results.Length);
		}
		catch (Exception ex)
		{
			if (!CallerIsCurrent()) { tcs.TrySetResult(0); return; }
			tcs.TrySetException(ex);
		}
	}
}
