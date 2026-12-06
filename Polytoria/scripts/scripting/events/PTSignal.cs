// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Services;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Script = Polytoria.Datamodel.Script;

namespace Polytoria.Scripting;


[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)]
public class PTSignal : IScriptObject
{
	public event Action? Subscribed;
	public event Action? Unsubscribed;
	internal Action? BeforeConnect { get; set; }
	internal bool DefersAncestryChanges { get; set; }

	private List<PTCallback>? _ptCallbacks;

	private List<long>? _connectionOrder;
	private Dictionary<long, PTCallback>? _callbacksByConnectionId;
	private long _nextConnectionId;
	private bool _trackInvocations;
	private InvocationTracker? _invocationTracker;
	private readonly record struct DispatchEntry(PTCallback Callback, long ConnectionId);
	private sealed class InvocationTracker
	{
		internal readonly object Sync = new();
		internal readonly HashSet<Task> Pending = [];
	}

	private static readonly Dictionary<Script, List<PTSignal>> _subscribedScripts = [];
	private static readonly HashSet<Script> _scriptsBeingCleaned = [];

	internal bool HasConnections => _ptCallbacks is { Count: > 0 };
    internal int ConnectionCount => _ptCallbacks?.Count ?? 0;
    internal bool TracksInvocations => _trackInvocations;

    internal void EnableInvocationTracking()
    {
        if (_trackInvocations) return;
        _invocationTracker = new InvocationTracker();
        _trackInvocations = true;
    }

    internal void TrackInvocation(Task invocation)
    {
        InvocationTracker? tracker = _invocationTracker;
        if (tracker == null || invocation.IsCompleted) return;
        lock (tracker.Sync) tracker.Pending.Add(invocation);
        _ = invocation.ContinueWith(done =>
        {
            _ = done.Exception;
            lock (tracker.Sync) tracker.Pending.Remove(done);
        }, TaskScheduler.Default);
    }

    internal Task PendingInvocations() => _invocationTracker is { } tracker
        ? WaitForInvocations(tracker)
        : Task.CompletedTask;

    private static async Task WaitForInvocations(InvocationTracker tracker)
    {
        while (true)
        {
            Task[] pending;
            lock (tracker.Sync)
                pending = tracker.Pending.Where(task => !task.IsCompleted).ToArray();
            if (pending.Length == 0) return;
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    [ScriptLegacyMethod("ConnectParallel")]
    public PTSignalConnection ConnectParallel(PTCallback callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (callback.Disposed || callback.ResourcesReleased) throw new ArgumentException("Cannot connect a released callback", nameof(callback));
        if (callback.FromScript is not { } script || script.LanguageProvider is not Luau.LuauProvider provider
            || provider.ActorOwner == null || script.Root.Network.IsServer != true)
            throw new InvalidOperationException("ConnectParallel requires a server script under an Actor");
        var parallel = provider.CloneParallelCallback(callback);
        try { return Connect(parallel); }
        catch { parallel.Dispose(); throw; }
    }

	public void Invoke(params object?[]? args)
	{
		InvokeDirect(args ?? []);
	}

	public void InvokeDirect(object?[] args)
	{
		long connectionCutoff = Interlocked.Read(ref _nextConnectionId);
		if (!Polytoria.Shared.PT.IsMainThread() && Polytoria.Shared.Globals.GDAvailable)
		{
			// Capture the subscription epoch before deferring. On the main thread
			// we can safely inspect the mutable connection lists, while the cutoff
			// prevents listeners connected after this emission from seeing it.
			long deferredCutoff = connectionCutoff;
			object?[] ownedArgs = (object?[])args.Clone();
			Polytoria.Shared.PT.CallOnMainThread(() => InvokeDirectAtCutoff(ownedArgs, deferredCutoff));
			return;
		}
		InvokeDirectAtCutoff(args, connectionCutoff);
	}

	private void InvokeDirectAtCutoff(object?[] args, long connectionCutoff)
	{
		if (_ptCallbacks is not { Count: > 0 }) return;
		// Callbacks may disconnect any listener, clear the signal, or recursively
		// fire it. A pooled snapshot avoids both mutable-list indexing and a fresh
		// retained array for every physics/input event.
		int count = _ptCallbacks.Count;
		List<Exception>? cleanupFailures = null;
		object?[]? deferredArgs = null;
		var callbacks = ArrayPool<DispatchEntry>.Shared.Rent(count);
		for (int i = 0; i < count; i++)
		{
			long connectionId = _connectionOrder![i];
			if (connectionId <= connectionCutoff) callbacks[i] = new(_ptCallbacks[i], connectionId);
			else callbacks[i] = default;
		}
		try
		{
			for (int i = count - 1; i >= 0; i--)
			{
				var entry = callbacks[i];
				if (entry.ConnectionId == 0) continue;
				PTCallback cb = entry.Callback;
				if (!HasConnection(cb, entry.ConnectionId)) continue;
				if (cb.Disposed || cb.ResourcesReleased)
				{
					try { Disconnect(cb); }
					catch (Exception error) { (cleanupFailures ??= []).Add(error); }
					continue;
				}
				if (GetDeferredWorld(cb) is { } world)
				{
					QueueDeferred(world, entry, deferredArgs ??= (object?[])args.Clone());
					continue;
				}
				try { cb.InvokeDirect(args, this); }
				catch (Exception ex) { GD.PushError($"PTCallback Length: {args.Length} : " + ex.ToString()); }
			}
		}
		finally { ArrayPool<DispatchEntry>.Shared.Return(callbacks, clearArray: true); }
		ThrowCleanupFailures(cleanupFailures);
	}

	public void InvokeOne(object? arg)
	{
		long connectionCutoff = Interlocked.Read(ref _nextConnectionId);
		if (!Polytoria.Shared.PT.IsMainThread() && Polytoria.Shared.Globals.GDAvailable)
		{
			long deferredCutoff = connectionCutoff;
			object? deferredArg = arg;
			Polytoria.Shared.PT.CallOnMainThread(() => InvokeOneAtCutoff(deferredArg, deferredCutoff));
			return;
		}
		InvokeOneAtCutoff(arg, connectionCutoff);
	}

	private void InvokeOneAtCutoff(object? arg, long connectionCutoff)
	{
		if (_ptCallbacks is not { Count: > 0 }) return;
		object?[]? trackedArgs = _trackInvocations ? [arg] : null;
		object?[]? deferredArgs = trackedArgs;
		int count = _ptCallbacks.Count;
		List<Exception>? cleanupFailures = null;
		var callbacks = ArrayPool<DispatchEntry>.Shared.Rent(count);
		for (int i = 0; i < count; i++)
		{
			long connectionId = _connectionOrder![i];
			if (connectionId <= connectionCutoff) callbacks[i] = new(_ptCallbacks[i], connectionId);
			else callbacks[i] = default;
		}
		try
		{
			for (int i = count - 1; i >= 0; i--)
			{
				var entry = callbacks[i];
				if (entry.ConnectionId == 0) continue;
				PTCallback cb = entry.Callback;
				if (!HasConnection(cb, entry.ConnectionId)) continue;
				if (cb.Disposed || cb.ResourcesReleased)
				{
					try { Disconnect(cb); }
					catch (Exception error) { (cleanupFailures ??= []).Add(error); }
					continue;
				}
				if (GetDeferredWorld(cb) is { } world)
				{
					QueueDeferred(world, entry, deferredArgs ??= [arg]);
					continue;
				}
				try
				{
					if (trackedArgs != null) cb.InvokeDirect(trackedArgs, this);
					else cb.InvokeOne(arg);
				}
				catch (Exception ex) { GD.PushError("PTCallback Length: 1 : " + ex.ToString()); }
			}
		}
		finally { ArrayPool<DispatchEntry>.Shared.Return(callbacks, clearArray: true); }
		ThrowCleanupFailures(cleanupFailures);
	}

	private World? GetDeferredWorld(PTCallback callback)
	{
		World? world = callback.FromScript?.Root;
		if (world?.IsRobloxCompatibilityWorld != true) return null;
		int? behavior = world.Environment?.RobloxSignalBehaviorValue;
		return behavior == 2 || behavior == 3 && DefersAncestryChanges ? world : null;
	}

	private void QueueDeferred(World world, DispatchEntry entry, object?[] args)
	{
		TaskCompletionSource? queued = _trackInvocations ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
		if (queued != null) TrackInvocation(queued.Task);
		void Finish() => queued?.TrySetResult();
		world.QueueDeferredRobloxSignal(() =>
		{
			try
			{
				if (IsConnected(entry.Callback, entry.ConnectionId))
					entry.Callback.InvokeDirect(args, this);
			}
			catch (Exception error) { GD.PushError(error.ToString()); }
			finally { Finish(); }
		}, queued == null ? null : Finish);
	}

	private bool HasConnection(PTCallback callback, long id) => _callbacksByConnectionId != null
		&& _callbacksByConnectionId.TryGetValue(id, out PTCallback? current) && ReferenceEquals(current, callback);
	internal bool IsConnected(PTCallback? callback, long id) => callback is { Disposed: false, ResourcesReleased: false } && HasConnection(callback, id);
	internal void DisconnectConnection(PTCallback callback, long id) => DisconnectConnectionCore(callback, id);

	private static List<PTSignal> GetSignalListFromScript(Script s)
	{
		if (!_subscribedScripts.TryGetValue(s, out List<PTSignal>? signals))
		{
			signals = [];
			_subscribedScripts[s] = signals;
		}
		return signals;
	}

	private void AddThisSignalToScript(Script s)
	{
		List<PTSignal> signals = GetSignalListFromScript(s);
		if (!signals.Contains(this))
		{
			signals.Add(this);
		}
	}

	private void RemoveThisSignalFromScript(Script s)
	{
		if (!_subscribedScripts.TryGetValue(s, out List<PTSignal>? signals)) return;
		if (_ptCallbacks?.Any(callback => callback.FromScript == s) == true) return;

		signals.Remove(this);
		if (signals.Count == 0)
		{
			_subscribedScripts.Remove(s);
		}
	}

	[ScriptMethod]
	public PTSignalConnection Connect(PTCallback action)
	{
		ArgumentNullException.ThrowIfNull(action);
		if (action.Disposed || action.ResourcesReleased) throw new ArgumentException("Cannot connect a released callback", nameof(action));
		if (RejectClosingScriptCallback(action)) return default;
		PTSignalConnection sc = new() { Callback = action, Signal = this };
		BeforeConnect?.Invoke();
		if (action.Disposed || action.ResourcesReleased) throw new ArgumentException("Callback was released during registration", nameof(action));
		if (RejectClosingScriptCallback(action)) return default;

		long connectionId = checked(_nextConnectionId + 1);
		(_ptCallbacks ??= []).Add(action);
		(_connectionOrder ??= []).Add(connectionId);
		(_callbacksByConnectionId ??= []).Add(connectionId, action);
		Interlocked.Exchange(ref _nextConnectionId, connectionId);
		sc.ConnectionId = connectionId;
		action.SignalOwners++;
		if (action.FromScript != null)
		{
			AddThisSignalToScript(action.FromScript);
		}
		try { Subscribed?.Invoke(); }
		catch (Exception registrationFailure)
		{
			try { DisconnectConnection(action, sc.ConnectionId); }
			catch (Exception rollbackFailure) { throw new AggregateException("Signal registration failed", registrationFailure, rollbackFailure); }
			throw;
		}
		if (HasConnection(action, sc.ConnectionId) && (action.Disposed || action.ResourcesReleased)) Disconnect(action);

		return sc;
	}
	private static bool RejectClosingScriptCallback(PTCallback action)
	{
		if (action.FromScript is not { } closing || !_scriptsBeingCleaned.Contains(closing)) return false;
		// Balance temporary ownership without disturbing other subscriptions.
		action.SignalOwners++;
		ReleaseCallback(action);
		return true;
	}

	public void Connect(Action action)
	{
		ArgumentNullException.ThrowIfNull(action);
		PTCallback cb = new(_ => action()) { OriginalDelegate = action, SingleAction = _ => action() };
		Connect(cb);
	}

	public void Connect(Action<object> action)
	{
		ArgumentNullException.ThrowIfNull(action);
		PTCallback cb = new(args => action(args?.Length > 0 ? args[0]! : null!)) { OriginalDelegate = action, SingleAction = action };
		Connect(cb);
	}

	public void Connect(Delegate del)
	{
		ArgumentNullException.ThrowIfNull(del);
		if (del is Action a) { Connect(a); return; }
		if (del is Action<object?[]> aArgs)
		{
			if (_ptCallbacks?.Any(c => c.OriginalDelegate?.Equals(aArgs) == true) == true)
			{
				GD.PushWarning("This delegate already exists");
				return;
			}
			Connect(new PTCallback(aArgs) { OriginalDelegate = aArgs });
			return;
		}

		if (_ptCallbacks?.Any(c => c.OriginalDelegate == del) == true)
		{
			GD.PushWarning("This delegate already exists");
			return;
		}

		int paramCount = del.Method.GetParameters().Length;
		bool takesArray = paramCount == 1 && del.Method.GetParameters()[0].ParameterType == typeof(object[]);

		PTCallback cb = new(args => del.DynamicInvoke(takesArray ? [args] : args)) { OriginalDelegate = del };
		Connect(cb);
	}

	public void Connect<T>(Action<T> action)
	{
		ArgumentNullException.ThrowIfNull(action);
		if (_ptCallbacks?.Any(c => c.OriginalDelegate?.Equals(action) == true) == true)
		{
			GD.PushWarning("This delegate already exists");
			return;
		}

		PTCallback cb = new(args =>
		{
			action((T)args[0]!);
		})
		{
			OriginalDelegate = action
		};
		Connect(cb);
	}

	public void Connect<T1, T2>(Action<T1, T2> action)
	{
		ArgumentNullException.ThrowIfNull(action);
		if (_ptCallbacks?.Any(c => c.OriginalDelegate?.Equals(action) == true) == true)
		{
			GD.PushWarning("This delegate already exists");
			return;
		}

		PTCallback cb = new(args =>
		{
			action((T1)args[0]!, (T2)args[1]!);
		})
		{
			OriginalDelegate = action
		};
		Connect(cb);
	}

	public void Connect<T1, T2, T3>(Action<T1, T2, T3> action)
	{
		ArgumentNullException.ThrowIfNull(action);
		if (_ptCallbacks?.Any(c => c.OriginalDelegate?.Equals(action) == true) == true)
		{
			GD.PushWarning("This delegate already exists");
			return;
		}

		PTCallback cb = new(args =>
		{
			action((T1)args[0]!, (T2)args[1]!, (T3)args[2]!);
		})
		{
			OriginalDelegate = action
		};
		Connect(cb);
	}

	public void Connect<T1, T2, T3, T4>(Action<T1, T2, T3, T4> action)
	{
		ArgumentNullException.ThrowIfNull(action);
		if (_ptCallbacks?.Any(c => c.OriginalDelegate?.Equals(action) == true) == true)
		{
			GD.PushWarning("This delegate already exists");
			return;
		}

		PTCallback cb = new(args =>
		{
			action((T1)args[0]!, (T2)args[1]!, (T3)args[2]!, (T4)args[3]!);
		})
		{
			OriginalDelegate = action
		};
		Connect(cb);
	}

	[ScriptMethod]
	public void Disconnect(PTCallback action)
	{
		if (_ptCallbacks == null || _connectionOrder == null) return;
		long[] connectionIds = _connectionOrder
			.Where((_, index) => ReferenceEquals(_ptCallbacks[index], action)).ToArray();
		List<Exception>? failures = null;
		foreach (long connectionId in connectionIds)
		{
			try { DisconnectConnectionCore(action, connectionId); }
			catch (Exception error) { (failures ??= []).Add(error); }
		}
		ThrowCleanupFailures(failures);
	}

	private void DisconnectConnectionCore(PTCallback action, long connectionId)
	{
		if (!HasConnection(action, connectionId)) return;
		_callbacksByConnectionId!.Remove(connectionId);
		int index = _connectionOrder!.IndexOf(connectionId);
		if (index >= 0)
		{
			_connectionOrder.RemoveAt(index);
			_ptCallbacks!.RemoveAt(index);
		}
		Script? owner = action.FromScript;
		List<Exception>? failures = null;
		try { ReleaseCallback(action); }
		catch (Exception error) { (failures ??= []).Add(error); }
		try { if (owner != null) RemoveThisSignalFromScript(owner); }
		catch (Exception error) { (failures ??= []).Add(error); }
		try { Unsubscribed?.Invoke(); }
		catch (Exception error) { (failures ??= []).Add(error); }
		if (failures is { Count: 1 }) ExceptionDispatchInfo.Capture(failures[0]).Throw();
		if (failures is { Count: > 1 }) throw new AggregateException("Signal disconnection failed", failures);
	}
	private static void ReleaseCallback(PTCallback action)
	{
		if (--action.SignalOwners > 0) return;
		Exception? releaseFailure = null;
		try { ScriptService.FreePTCallback(action); }
		catch (Exception error) { releaseFailure = error; }
		try { action.Dispose(); }
		catch (Exception error)
		{
			if (releaseFailure != null) throw new AggregateException("Callback release failed", releaseFailure, error);
			throw;
		}
		if (releaseFailure != null) ExceptionDispatchInfo.Capture(releaseFailure).Throw();
	}

	public void Disconnect(Action action)
	{
		var cb = _ptCallbacks?.FirstOrDefault(c => c.OriginalDelegate?.Equals(action) == true);
		if (cb == null) return;
		Disconnect(cb);
	}

	public void Disconnect(Action<object?[]> action)
	{
		var cb = _ptCallbacks?.FirstOrDefault(c => c.OriginalDelegate?.Equals(action) == true);
		if (cb == null) return;
		Disconnect(cb);
	}

	public void Disconnect(Delegate del)
	{
		if (del is Action a) { Disconnect(a); return; }
		if (del is Action<object?[]> aArgs) { Disconnect(aArgs); return; }

		var cb = _ptCallbacks?.FirstOrDefault(c => c.OriginalDelegate == del);
		if (cb == null) return;
		Disconnect(cb);
	}

	public void Disconnect<T>(Action<T> action)
	{
		var cb = _ptCallbacks?.FirstOrDefault(c => c.OriginalDelegate?.Equals(action) == true);
		if (cb == null) return;
		Disconnect(cb);
	}

	public void Disconnect<T1, T2>(Action<T1, T2> action)
	{
		var cb = _ptCallbacks?.FirstOrDefault(c => c.OriginalDelegate?.Equals(action) == true);
		if (cb == null) return;
		Disconnect(cb);
	}

	public void Disconnect<T1, T2, T3>(Action<T1, T2, T3> action)
	{
		var cb = _ptCallbacks?.FirstOrDefault(c => c.OriginalDelegate?.Equals(action) == true);
		if (cb == null) return;
		Disconnect(cb);
	}

	public void Disconnect<T1, T2, T3, T4>(Action<T1, T2, T3, T4> action)
	{
		var cb = _ptCallbacks?.FirstOrDefault(c => c.OriginalDelegate?.Equals(action) == true);
		if (cb == null) return;
		Disconnect(cb);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.ToString)]
	public static string ToString(PTSignal? _)
	{
		return "<PTSignal>";
	}

	[ScriptMethod]
	public async Task<object?[]> Wait([ScriptingCaller] Script? caller = null)
	{
		// Use the current host-call scope when this wait came from a coroutine;
		// direct native callers still inherit script shutdown cancellation.
		CancellationToken cancellationToken = Luau.LuauProvider.HostCallCancellation(caller);
		TaskCompletionSource<object?[]> tcs = new();
		PTCallback? callback = null;
		callback = new(args =>
		{
			try { if (callback != null) Disconnect(callback); }
			finally { tcs.TrySetResult(args ?? []); }
		})
		{
			FromScript = caller
		};
		try
		{
			// Reject an already-cancelled coroutine before installing a listener.
			cancellationToken.ThrowIfCancellationRequested();
			Connect(callback);
			using CancellationTokenRegistration registration = cancellationToken.Register(
				static state => ((TaskCompletionSource<object?[]>)state!).TrySetCanceled(), tcs);
			return await tcs.Task;
		}
		finally { Polytoria.Shared.PT.CallOnMainThread(() => Disconnect(callback)); }
	}

	[ScriptMethod]
	public PTSignalConnection Once(PTCallback action)
	{
		ArgumentNullException.ThrowIfNull(action);
		if (action.Disposed || action.ResourcesReleased) throw new ArgumentException("Cannot connect a released callback", nameof(action));
		bool firing = false;
		action.SignalOwners++;
		void Release()
		{
			ReleaseCallback(action);
		}
		PTCallback handler = null!;
		handler = new(args =>
		{
			// Unsubscribe before invocation so recursive fires cannot run twice.
			// Retain the original Lua reference until the invocation finishes.
			firing = true;
			List<Exception>? failures = null;
			try { Disconnect(handler); }
			catch (Exception error) { (failures ??= []).Add(error); }
			try { action.InvokeDirect(args, this); }
			catch (Exception error) { (failures ??= []).Add(error); }
			try { Release(); }
			catch (Exception error) { (failures ??= []).Add(error); }
			finally { firing = false; }
			if (failures is { Count: 1 }) ExceptionDispatchInfo.Capture(failures[0]).Throw();
			if (failures is { Count: > 1 }) throw new AggregateException("One-shot callback failed", failures);
		}) { FromScript = action.FromScript, OriginalDelegate = action.OriginalDelegate };
		handler.DisposeAction = () => { if (!firing) Release(); };
		try { return Connect(handler); }
		catch (Exception registrationFailure)
		{
			List<Exception>? failures = null;
			try { Disconnect(handler); }
			catch (Exception error) { (failures ??= []).Add(error); }
			try { handler.Dispose(); }
			catch (Exception error) { (failures ??= []).Add(error); }
			if (failures != null)
			{
				failures.Insert(0, registrationFailure);
				throw new AggregateException("One-shot registration failed", failures);
			}
			throw;
		}
	}

	public PTSignalConnection Once(Action<object> action) => OnceNative(action, args => action(args.Length > 0 ? args[0]! : null!));
	public PTSignalConnection Once(Action action) => OnceNative(action, _ => action());
	public PTSignalConnection Once(Action<object?[]> action) => OnceNative(action, action);
	public PTSignalConnection Once(Delegate action)
	{
		ArgumentNullException.ThrowIfNull(action);
		if (action is Action<object> one) return Once(one);
		if (action is Action<object?[]> array) return Once(array);
		return OnceNative(action, args => action.DynamicInvoke(args));
	}
	public PTSignalConnection Once<T>(Action<T> action) => OnceNative(action, args => action((T)args[0]!));
	public PTSignalConnection Once<T1,T2>(Action<T1,T2> action) => OnceNative(action, args => action((T1)args[0]!, (T2)args[1]!));
	public PTSignalConnection Once<T1,T2,T3>(Action<T1,T2,T3> action) => OnceNative(action, args => action((T1)args[0]!, (T2)args[1]!, (T3)args[2]!));
	public PTSignalConnection Once<T1,T2,T3,T4>(Action<T1,T2,T3,T4> action) => OnceNative(action, args => action((T1)args[0]!, (T2)args[1]!, (T3)args[2]!, (T4)args[3]!));

	private PTSignalConnection OnceNative(Delegate action, Action<object?[]> invoke)
	{
		ArgumentNullException.ThrowIfNull(action);
		return Once(new PTCallback(invoke) { OriginalDelegate = action });
	}

	public void DisconnectAll()
	{
		// Detach before freeing: provider cleanup can itself mutate subscriptions.
		PTCallback[] callbacks = _ptCallbacks?.Distinct<PTCallback>(ReferenceEqualityComparer.Instance).ToArray() ?? [];
		List<Exception>? failures = null;
		foreach (var callback in callbacks)
		{
			try { Disconnect(callback); }
			catch (Exception error) { (failures ??= []).Add(error); }
		}
		List<Script> keys = [.. _subscribedScripts.Keys];
		foreach (var key in keys)
		{
			RemoveThisSignalFromScript(key);
		}
		ThrowCleanupFailures(failures);
	}
	private static void ThrowCleanupFailures(List<Exception>? failures)
	{
		if (failures is { Count: > 0 }) throw new AggregateException("Signal cleanup failed", failures);
	}

	/// <summary>
	/// Disconnect all callbacks related to the target script
	/// </summary>
	/// <param name="s"></param>
	public void DisconnectFromScript(Script s)
	{
		if (_ptCallbacks == null) return;
		List<Exception>? failures = null;
		foreach (PTCallback cb in _ptCallbacks.Distinct<PTCallback>(ReferenceEqualityComparer.Instance).ToArray())
		{
			if (cb.Disposed || cb.ResourcesReleased || cb.FromScript == s)
			{
				try { Disconnect(cb); }
				catch (Exception error) { (failures ??= []).Add(error); }
			}
		}
		ThrowCleanupFailures(failures);
	}

	/// <summary>
	/// Cleanup all PTSignals from target script
	/// </summary>
	/// <param name="s"></param>
	public static void CleanupScript(Script s)
	{
		if (_subscribedScripts.TryGetValue(s, out List<PTSignal>? signals))
		{
			if (!_scriptsBeingCleaned.Add(s)) return;
			List<Exception>? failures = null;
			try
			{
				foreach (PTSignal signal in signals.ToArray())
				{
					try { signal.DisconnectFromScript(s); }
					catch (Exception error) { (failures ??= []).Add(error); }
				}
				_subscribedScripts.Remove(s);
			}
			finally { _scriptsBeingCleaned.Remove(s); }
			ThrowCleanupFailures(failures);
		}
	}
}

public struct PTSignalConnection() : IScriptObject
{
	internal PTSignal Signal = null!;
	internal PTCallback Callback = null!;
	internal long ConnectionId;
	[ScriptProperty] public readonly bool Connected => Signal?.IsConnected(Callback, ConnectionId) == true;

	[ScriptMethod]
	public readonly void Disconnect()
	{
		Signal?.DisconnectConnection(Callback, ConnectionId);
	}
}

public class PTSignal<T1> : PTSignal { }
public class PTSignal<T1, T2> : PTSignal { }
public class PTSignal<T1, T2, T3> : PTSignal { }
public class PTSignal<T1, T2, T3, T4> : PTSignal { }
