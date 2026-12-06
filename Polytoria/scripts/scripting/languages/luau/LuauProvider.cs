// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Data;
using Polytoria.Datamodel.Resources;
using Polytoria.Datamodel.Services;
#if DEBUG
using Polytoria.DatamodelTest;
#endif
using Polytoria.Enums;
using Polytoria.Scripting.Extensions;
using Polytoria.Scripting.Datatypes;
using Polytoria.Scripting.Libraries;
using Polytoria.Shared;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using System.Threading;
using Script = Polytoria.Datamodel.Script;
using System.Diagnostics;
using Polytoria.Compatibility.Roblox;

namespace Polytoria.Scripting.Luau;

public sealed partial class LuauProvider : IScriptLanguageProvider
{
	private const DynamicallyAccessedMemberTypes DynamicallyAccessedTypes = DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods;
	private const int GCStepThreshold = 100;

	private static readonly Dictionary<Type, MethodInfo?> _gdToProxy = [];
	// A shared closure can be registered by several script runs. Its native
	// pointer alone does not identify the owner of that registration.
	private static readonly Dictionary<(IntPtr Function, LuaState OwnerState), PTCallbackData> _ptrToCallback = [];
	private static readonly Dictionary<PTCallback, PTCallbackData> _callbackToData = [];
	private readonly RequireWaitGraph _requireWaitGraph = new();
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, object> _ptrToObject = new();
	private static readonly Dictionary<Type, LuaExtensionMethod[]> _luaExtensionMethodCache = [];
	private static readonly Dictionary<Type, string> _metatableKeyCache = [];
	private static readonly Dictionary<Type, string> _enumMetatableKeyCache = [];
	private static readonly Dictionary<Type, (string Name, int Value)[]> _enumEntriesCache = [];
	private static readonly (string Name, Type Type)[] RobloxCompatibilityGlobals =
	[
		("CFrame", typeof(RobloxCFrame)), ("UDim", typeof(RobloxScriptUDim)), ("UDim2", typeof(RobloxScriptUDim2)),
		("TweenInfo", typeof(RobloxTweenInfo)),
		("PhysicalProperties", typeof(RobloxPhysicalProperties)),
		("RaycastParams",typeof(RobloxRaycastParams)),
		("BrickColor", typeof(RobloxBrickColor)), ("Color3", typeof(PTColor)),
		("Ray", typeof(RobloxRay)), ("Region3", typeof(RobloxRegion3)), ("Rect", typeof(RobloxRect)),
        ("Vector3int16",typeof(RobloxVector3int16)),("Region3int16",typeof(RobloxRegion3int16)),
		("NumberRange", typeof(RobloxNumberRange)), ("NumberSequence", typeof(RobloxNumberSequence)),
		("NumberSequenceKeypoint", typeof(RobloxNumberSequenceKeypoint)),
		("ColorSequence", typeof(RobloxColorSequence)), ("ColorSequenceKeypoint", typeof(RobloxColorSequenceKeypoint)),
	];
	private const string WeakUserdataCache = "__UDCACHE";
	private const string RobloxSharedGlobalsRegistryKey = "__ROBLOX_SHARED_GLOBALS";

	private static readonly ConditionalWeakTable<object, string> _objectIDS = new();
	private static long _nextObjectID;

	private int _allocsSinceLastGC;
	private int _releasedThreadsSinceLastGC;
	private readonly HashSet<Script> _activeScripts = [];
	private readonly ConditionalWeakTable<Script, Dictionary<string, Task>> _frameCallbacks = new();
	private bool _disposed;

	internal LuaState GlobalLuaState = null!;

	private static readonly IntPtr _internalScriptPtr = 0x61;
	private static readonly IntPtr _loggerPtr = 0x67;

	public static readonly Dictionary<string, Type> LuaLibraries = new()
	{
		{ "json", typeof(LuaLibJSON) },
		{ "guid", typeof(LuaLibGUID) },
	};

	public static readonly Dictionary<string, Type> LuaExtensions = new()
	{
		{ "math", typeof(LuaExtensionMath) },
	};

	public static readonly Dictionary<string, Type> EnumMapCompatibility = new()
	{
		{ "CameraMode", typeof(Camera.LegacyCameraModeEnum) },
		{ "CollisionType", typeof(Datamodel.Mesh.CollisionTypeEnum) },
		{ "TextFontPreset", typeof(BuiltInFontAsset.BuiltInTextFontPresetEnum) },
		{ "TextJustify", typeof(TextVerticalAlignmentEnum) },
		{ "TweenType", typeof(LeanTweenType) },
		{ "KeyCode", typeof(LegacyKeyCode) },
		{ "PartShape", typeof(Part.LegacyShapeEnum) },
	};

	public static readonly string[] DisallowedGlobals =
	[
		"load",
		"loadfile",
		"loadstring",
		"dofile",
		"package",
		"io",
		"setfenv",
		"getfenv",
		"jit",
		"ffi",
		"module",
		"thread",
	];

	private static LuauProvider? _defaultProvider;
	public static LuauProvider Singleton => ParallelLuauScheduler.ExecutingProvider ?? _defaultProvider!;
	internal RobloxActor? ActorOwner { get; }

	static LuauProvider()
	{
		foreach ((Type target, Type proxy) in ScriptService.ProxyMap)
		{
			RegisterProxy(target, proxy);
		}
	}

	public LuauProvider() : this(null) { }

	internal LuauProvider(RobloxActor? actor)
	{
		ActorOwner = actor;
		_castella = new Castella();
		_castella.Provider = this;
		if (actor == null) _defaultProvider = this;
		try
		{
		LuaState state = new(_castella);
		GlobalLuaState = state;
		_castella.Bind(state);
		if (actor != null) ParallelLuauScheduler.InstallInterrupt(state);
		InitializeCache(state);
		state.OpenLibs();

		// Roblox compatibility scripts share one mutable _G table within the
		// server VM. Keep it outside the readonly standard-library graph so a
		// bootstrap script can publish state consumed by scripts that start later.
		state.NewTable();
		state.SetField(LuaState.LUA_REGISTRYINDEX, RobloxSharedGlobalsRegistryKey);

		foreach (string item in DisallowedGlobals)
		{
			state.PushNil();
			state.SetGlobal(item);
		}

		// Register custom coroutine.resume
		state.GetGlobal("coroutine");
		state.PushCFunction(LuaCoroutineResume, "coroutine.resume");
		state.SetField(-2, "resume");

		state.PushCFunction(LuaCoroutineWrap, "coroutine.wrap");
		state.SetField(-2, "wrap");

		RegisterLuaExtensions(state);

		// Set all global library tables to read-only
		state.PushNil();
		while (state.Next(LuaState.LUA_GLOBALSINDEX))
		{
			if (state.IsTable(-1))
				state.SetReadOnly(-1, true);
			state.Pop(1);
		}

		// Set all builtin metatables to read-only
		state.PushString("");
		if (state.GetMetaTable(-1) != LuaType.Nil)
		{
			state.SetReadOnly(-1, true);
			state.Pop(2); // pop metatable + string
		}
		else
		{
			state.Pop(1); // pop string
		}
		}
		catch
		{
			GlobalLuaState?.Dispose();
			if (!_castella.Closed) _castella.NativeClosed();
			if (ReferenceEquals(_defaultProvider, this)) _defaultProvider = null;
			throw;
		}
	}

	public void Run(Script script)
	{
		PT.Print("Running script: ", script.LuaPath);
		LuaState state;
		try
		{
			state = InitializeScript(script);
		}
		catch (Exception e)
		{
			script.Root.ScriptService.Logger.LogError(script, e.Message);
			Close(script);
			return;
		}

		// Try compile
		try
		{
			script.TryCompile();
		}
		catch (Exception e)
		{
			script.Root.ScriptService.Logger.LogError(script, e.Message);
			Close(script);
			return;
		}

		// Load & Run
		try
		{
			state.Load(script.LuaPath, script.Bytecode!);

			async void run()
			{
				await ResumeThread(state, null, 0, isMainThread: true, threadIsRooted: true);
			}

			run();
		}
		catch (Exception e)
		{
			script.Root.ScriptService.Logger.LogError(script, e.Message);
			Close(script);
		}
	}

	public byte[] CompileSource(string source)
	{
		return LuaState.Compile(source);
	}

	public LuaState InitializeScript(Script script)
	{
		LuaState state = NewThread(GlobalLuaState);
		script.LuauStateRef = GlobalLuaState.Ref();
		script.LuauState = state;
		script.LanguageProvider = this;
		script.LuauActive = true;
		script.LuauCancellation?.Dispose();
		script.LuauCancellation = new();
		_activeScripts.Add(script);

		state.SandboxGlobals();
		if (script.Compatibility)
		{
			state.GetField(LuaState.LUA_REGISTRYINDEX, RobloxSharedGlobalsRegistryKey);
			state.PushValue(-1);
			state.SetGlobal("_G");
			state.SetGlobal("shared");
		}

		// Internal script
		SetGlobalTablePtr(state, _internalScriptPtr, script);
		SetGlobalTablePtr(state, _loggerPtr, script.Root.ScriptService.Logger);

		state.Register("print", LuaPrint);
		state.Register("warn", LuaWarn);
		state.Register("wait", LuaWait);
		state.Register("spawn", LuaSpawn);
		state.Register("Spawn", LuaSpawn);
		state.Register("delay", LuaDelay);
		state.Register("Delay", LuaDelay);
		state.Register("tick", LuaTick);
		state.Register("time", LuaTime);
		state.Register("require", LuaRequire);
		state.Register("pcall", LuaPCall);
		if (script.Compatibility)
			state.Register("LoadLibrary", LuaLoadLibrary);

#if DEBUG
		// Test special function
		if (DatamodelTestEntry.IsTesting)
		{
			state.Register("quit", LuaDMTestQuit);
		}
#endif

		// Randomize on start
		GD.Randomize();
		state.GetGlobal("math");
		state.GetField(-1, "randomseed");
		state.PushInteger((long)(GD.Randf() * 100000));
		state.Call(1, 0);
		state.Pop(1);

		foreach ((string name, Type lib) in LuaLibraries)
		{
			PushCSClass(state, lib);
			state.SetGlobal(name);
		}

		foreach ((string name, Type lib) in ScriptService.GlobalDataMap)
		{
			PushCSClass(state, lib);
			state.SetGlobal(name);
		}

		if (script.Compatibility)
		{
			if (ActorOwner != null) ParallelWorldReads.Install(state);
			state.PushCFunction(LuaRobloxTypeof, "typeof", parallelCallback: LuaRobloxTypeof);
			state.SetGlobal("typeof");
			foreach ((string name, Type type) in RobloxCompatibilityGlobals)
			{
				PushCSClass(state, type);
				state.SetGlobal(name);
			}

			PushValueToLua(state, RobloxEnumLibrary.Create());
			state.SetGlobal("Enum");

			state.NewTable();
			state.PushCFunction(LuaTaskWait, "task.wait"); state.SetField(-2, "wait");
			state.PushCFunction(LuaSpawn, "task.spawn"); state.SetField(-2, "spawn");
			state.PushCFunction(LuaDelay, "task.defer"); state.SetField(-2, "defer");
			state.PushCFunction(LuaDelay, "task.delay"); state.SetField(-2, "delay");
			state.PushCFunction(LuaTaskCancel, "task.cancel"); state.SetField(-2, "cancel");
			state.PushCFunction(ParallelLuauScheduler.Desynchronize, "task.desynchronize"); state.SetField(-2, "desynchronize");
			state.PushCFunction(ParallelLuauScheduler.Synchronize, "task.synchronize"); state.SetField(-2, "synchronize");
			state.SetGlobal("task");
		}

		state.PushString(Globals.AppVersion);
		state.SetGlobal("_POLY_VERSION");

		state.PushBoolean(true);
		state.SetGlobal("_POLY_2");

		// Expose all instantiatables
		foreach ((string name, Type type) in TypeRegistry.InstantiableTypes)
		{
#pragma warning disable IL2072 // Datamodel types has the reflections
			PushCSClass(state, type);
#pragma warning restore IL2072 // Target parameter argument does not satisfy 'DynamicallyAccessedMembersAttribute' in call to target method. The return value of the source method does not have matching annotations.
			state.SetGlobal(name);
		}

		Dictionary<string, IScriptObject?> staticObjects = ScriptService.GetStaticObjects(script.Root, script);

		foreach ((string key, IScriptObject? instance) in staticObjects)
		{
			PushValueToLua(state, instance);
			state.SetGlobal(key);
		}

		PushValueToLua(state, script.RuntimeModuleSource ?? script);
		state.SetGlobal("script");

		PushValueToLua(state, script.Root);
		state.SetGlobal("game");
		if (script.Compatibility)
		{
			PushValueToLua(state, script.Root);
			state.SetGlobal("Game");
			PushValueToLua(state, script.Root.Environment);
			state.SetGlobal("workspace");
			PushValueToLua(state, script.Root.Environment);
			state.SetGlobal("Workspace");
		}

		PushValueToLua(state, script.Root);
		state.SetGlobal("world");

		PushCSClass(state, typeof(Instance));
		state.SetGlobal("Instance");

		if (!script.Compatibility)
		{
			state.NewTable();
		}

		foreach ((string name, Type e) in ScriptService.EnumMap)
		{
			PushEnumTable(state, e);
			if (script.Compatibility)
			{
				state.SetGlobal(name);
			}
			else
			{
				state.SetField(-2, name);
			}
		}

		if (!script.Compatibility)
		{
			state.SetGlobal("Enums");
		}

		// Extra enum compatibility map
		if (script.Compatibility)
		{
			foreach ((string name, Type e) in EnumMapCompatibility)
			{
				PushEnumTable(state, e);
				state.SetGlobal(name);
			}
		}

		state.PushBoolean(script.Root.WorldID == 0);
		state.SetGlobal("_LOCALTEST");

		var mainThread = NewThread(state);
		script.LuauMainThreadRef = state.Ref();
		script.LuauMainThread = mainThread;

		return mainThread;
	}

	public async Task CallAsync(Script script, string funcName, object?[]? args)
	{
		if (script.LuauMainThread == null || !script.LuauMainThread.IsAlive)
		{
			throw new Exception("Target script is not active");
		}

		LuaState mainThread = script.LuauMainThread;
		LuaState? runState = script.LuauState;
		LuaState co;
		int coRef;

		lock (mainThread)
		{
			mainThread.GetGlobal(funcName);
			if (!mainThread.IsFunction(-1))
			{
				mainThread.Pop(1);
				return;
			}

			co = NewThread(mainThread);
			coRef = mainThread.Ref();
			TrackThreadReference(script, coRef);

			mainThread.XMove(co, 1);

			if (args != null)
			{
				foreach (object? arg in args)
					PushValueToLua(co, arg);
			}
		}

		try
		{
			await ResumeThread(co, mainThread, args?.Length ?? 0, threadIsRooted: true);
		}
		finally
		{
			if (ReferenceEquals(script.LuauState, runState))
				ReleaseThreadReference(script, coRef);
		}
	}

	private async Task CallFrameAsync(Script script, string funcName, double delta)
	{
		if (script.LuauMainThread == null || !script.LuauMainThread.IsAlive)
			throw new Exception("Target script is not active");

		LuaState mainThread = script.LuauMainThread;
		LuaState? runState = script.LuauState;
		LuaState co;
		int coRef;
		lock (mainThread)
		{
			mainThread.GetGlobal(funcName);
			if (!mainThread.IsFunction(-1))
			{
				mainThread.Pop(1);
				return;
			}

			co = NewThread(mainThread);
			coRef = mainThread.Ref();
			TrackThreadReference(script, coRef);
			mainThread.XMove(co, 1);
			co.PushNumber(delta);
		}

		try
		{
			await ResumeThread(co, mainThread, 1, threadIsRooted: true);
		}
		finally
		{
			if (ReferenceEquals(script.LuauState, runState))
				ReleaseThreadReference(script, coRef);
		}
	}

	public void Close(Script script)
	{
		if (script.LuauState == null) return;
		_frameCallbacks.Remove(script);
		LuaState state = script.LuauState;
		if (script is ModuleScript loadingModule)
		{
			loadingModule.LuauRequireCompletion?.TrySetCanceled();
			loadingModule.LuauRequireCompletion = null;
		}
		script.LuauActive = false;
        ParallelLuauScheduler.CancelScript(script);
		script.Ran = false;
		script.LuauCancellation?.Cancel();
		script.LuauCancellation?.Dispose();
		script.LuauCancellation = null;

		ReleaseThreadReferences(script);

		// Free function pointer references
		foreach (IntPtr funcPtr in script.LuauFunctionPointers.ToArray())
		{
			if (_ptrToCallback.TryGetValue((funcPtr, state), out PTCallbackData func))
			{
				try { func.Callback.ReleaseProviderResources(); }
				finally { func.Callback.Dispose(); }
			}
			_ptrToCallback.Remove((funcPtr, state));
		}
		script.LuauFunctionPointers.Clear();

		PTSignal.CleanupScript(script);

		foreach (int reference in script.LuauFunctionReferences)
			state.Unref(reference);
		script.LuauFunctionReferences.Clear();

		if (script is ModuleScript module && module.CachedLuauResultRef.HasValue)
		{
			state.Unref(module.CachedLuauResultRef.Value);
			module.CachedLuauResultRef = null;
		}

		if (script.LuauMainThreadRef.HasValue)
			state.Unref(script.LuauMainThreadRef.Value);
		if (script.LuauStateRef.HasValue)
			GlobalLuaState.Unref(script.LuauStateRef.Value);

		script.LuauMainThread?.ClearCastellaThreadData();
		state.ClearCastellaThreadData();
		script.LuauMainThread?.Dispose();
		state.Dispose();
		script.LuauMainThread = null;
		script.LuauState = null;
		script.LuauMainThreadRef = null;
		script.LuauStateRef = null;
		_activeScripts.Remove(script);

	}

	public void CallUpdate(Script script, double delta)
	{
		if (script.LuauMainThread == null || !script.LuauMainThread.IsAlive) return;
		string updateKeyword = "_Update";

		if (script.Compatibility)
		{
			updateKeyword = "_update";
		}

		CallFrameCallback(script, updateKeyword, delta);
	}

	public void CallFixedUpdate(Script script, double delta)
	{
		if (script.LuauMainThread == null || !script.LuauMainThread.IsAlive) return;
		string updateKeyword = "_FixedUpdate";

		if (script.Compatibility)
		{
			updateKeyword = "_fixed_update";
		}

		CallFrameCallback(script, updateKeyword, delta);
	}

	private void CallFrameCallback(Script script, string functionName, double delta)
	{
		Dictionary<string, Task> callbacks = _frameCallbacks.GetOrCreateValue(script);
		if (callbacks.TryGetValue(functionName, out Task? pending))
		{
			if (!pending.IsCompleted) return;

			callbacks.Remove(functionName);
			ObserveFrameCallback(script, functionName, pending);
		}

		if (script.LuauMainThread == null || !script.LuauMainThread.IsAlive) return;

		Task callback = CallFrameAsync(script, functionName, delta);
		if (callback.IsCompleted)
			ObserveFrameCallback(script, functionName, callback);
		else
			callbacks[functionName] = callback;
	}

	private static void ObserveFrameCallback(Script script, string functionName, Task callback)
	{
		try
		{
			callback.GetAwaiter().GetResult();
		}
		catch (Exception exception)
		{
			PT.PrintErr($"[{script.LuaPath}] {functionName} callback failed: ", exception);
		}
	}

	private void RegisterLuaExtensions(LuaState state)
	{
		Script s = GetScriptInstance(state);
		foreach ((string libName, Type type) in LuaExtensions)
		{
			state.GetGlobal(libName);
			try
			{
				foreach (LuaExtensionMethod extension in GetLuaExtensionMethods(type))
				{
					MethodInfo method = extension.Method;
					string methodName = extension.MethodName;
					HandlesLuaStateAttribute? handleLua = extension.HandleLuaState;

					int luaExt(IntPtr L)
					{
						LuaState innerState = LuaState.FromIntPtr(L);

						if (handleLua != null)
						{
							return (int)method.Invoke(null, [innerState])!;
						}

						int top = innerState.GetTop();
						object?[] args = new object?[top];
						for (int i = 0; i < top; i++)
						{
							args[i] = LuaToObject(innerState, i + 1, false);
						}

						try
						{
							object? val = method.Invoke(null, args);
							PushValueToLua(innerState, val);
							return 1;
						}
						catch (Exception ex)
						{
							innerState.Error(ex.Message);
							return 0;
						}
					}

					state.PushCFunction(luaExt, libName + "." + methodName);
					state.SetField(-2, methodName);
				}
			}
			finally
			{
				state.Pop(1);
			}
		}
	}

	private static LuaExtensionMethod[] GetLuaExtensionMethods(Type type)
	{
		if (_luaExtensionMethodCache.TryGetValue(type, out LuaExtensionMethod[]? cached)) return cached;
		List<LuaExtensionMethod> methods = [];
		foreach (MethodInfo method in type.GetMethods())
		{
			ScriptMethodAttribute? attribute = method.GetCustomAttribute<ScriptMethodAttribute>();
			if (attribute == null) continue;
			methods.Add(new LuaExtensionMethod(method, attribute.MethodName ?? method.Name,
				method.GetCustomAttribute<HandlesLuaStateAttribute>()));
		}
		LuaExtensionMethod[] result = methods.ToArray();
		_luaExtensionMethodCache.Add(type, result);
		return result;
	}

	private readonly record struct LuaExtensionMethod(
		MethodInfo Method,
		string MethodName,
		HandlesLuaStateAttribute? HandleLuaState);

	public static LuaState NewThread(LuaState from)
	{
		LuaState co = from.NewThread();
		return co;
	}

	private static void TrackThreadReference(Script? script, int reference)
	{
		if (script == null || reference <= 0) return;
		lock (script.LuauThreadReferences)
			script.LuauThreadReferences.Add(reference);
	}

	private static void ReleaseThreadReference(Script script, int reference)
	{
		lock (script.LuauThreadReferences)
		{
			if (!script.LuauThreadReferences.Remove(reference))
				return;
		}

		if (script.LanguageProvider is LuauProvider provider && !provider._disposed && provider.GlobalLuaState.IsCastellaValid)
		{
				provider.ClearCastellaThreadReference(reference);
			provider.GlobalLuaState.Unref(reference);

			if (++provider._releasedThreadsSinceLastGC >= GCStepThreshold)
			{
				provider._castella.Authority.Request(provider._castella.Domain, Casserole.RequestReason.ReleasedRoots);
				provider._releasedThreadsSinceLastGC = 0;
			}
		}
	}

	private void ReleaseThreadReferences(Script script)
	{
		int[] references;
		lock (script.LuauThreadReferences)
		{
			references = [.. script.LuauThreadReferences];
			script.LuauThreadReferences.Clear();
		}

		foreach (int reference in references) { ClearCastellaThreadReference(reference); GlobalLuaState.Unref(reference); }
	}

	public static async Task ResumeThread(LuaState thread, LuaState? from, int narg = 0, bool throwError = false, bool isMainThread = false, bool threadIsRooted = false, bool forbidYield = false)
	{
		Script script = GetScriptInstance(thread);
		if (script == null)
		{
			PT.PrintErr("Script not present in registry");
			return;
		}
		LuaState? runState = script.LuauState;
        CancellationToken continuationCancellation = TaskCancellation(thread, script);
        IntPtr resumedPointer = thread.State;
		int? ownedThreadRef = null;

		if (!threadIsRooted)
		{
			lock (thread)
			{
				thread.PushThread();
				ownedThreadRef = thread.Ref();
				TrackThreadReference(script, ownedThreadRef.Value);
			}
		}

		try
		{
			while (true)
			{
				if (!script.ShouldContinue || !ReferenceEquals(script.LuauState, runState) || !thread.IsCastellaValid || thread.IsThreadReset()) return;
				continuationCancellation.ThrowIfCancellationRequested();

				if (!thread.IsAlive)
				{
					PT.PrintErr("Pointer's null");
					break;
				}

				LuaStatus status;
                if (ParallelLuauScheduler.IsParallel(thread))
                    status = await ParallelLuauScheduler.Resume(thread, from, narg, continuationCancellation);
                else if (thread.CastellaPool is { } castellaPool)
				{
					using var execution = castellaPool.Root.EnterExecution();
                    status = ParallelLuauScheduler.ResumeSerial(thread, from, narg);
				}
				else status = ParallelLuauScheduler.ResumeSerial(thread, from, narg);

				if (!script.ShouldContinue || !ReferenceEquals(script.LuauState, runState) || !thread.IsCastellaValid || thread.IsThreadReset()) return;

				if (ParallelLuauScheduler.ConsumeTransition(thread) || status == LuaStatus.Break && ParallelLuauScheduler.IsParallel(thread)) { narg = 0; continue; }

				if (status == LuaStatus.OK || status == LuaStatus.Break)
				{
					break;
				}
				else if (status == LuaStatus.Yield)
				{
					if (forbidYield) throw new InvalidOperationException("UpdateAsync transform callbacks cannot yield.");
					ThreadData? threadData = GetThreadData(thread);
					if (threadData.HasValue)
					{
						// called via built-in function, wait
						Task<int> tsk = threadData.Value.Task;
						// A host wait can outlive its script (for example WaitForChild
						// on a surviving service). Closing the owner must release this
						// coroutine and its tracked callback without waiting for that task.
						narg = await tsk.WaitAsync(continuationCancellation);
						continue;
					}
					else
					{
						// called via coroutine.yield(), break here
						break;
					}
				}
				else
				{
					throw new Exception(thread.ToString(-1));
				}
			}
		}
		catch (Exception e)
		{
			if (!script.ShouldContinue || !ReferenceEquals(script.LuauState, runState) || !thread.IsCastellaValid
				|| thread.IsThreadReset() || e is OperationCanceledException && continuationCancellation.IsCancellationRequested)
				return;

			e = e.InnerException ?? e;

			string errorMsg = e.Message;

			if (e is SEHException)
			{
				errorMsg = thread.ToString(-1) ?? e.Message;
			}

			if (isMainThread && ReferenceEquals(script.LuauMainThread, thread))
			{
				script.LuauMainThread = null;
			}

			if (throwError)
			{
				// Return-bearing callbacks must report the callee, not merely the
				// caller's Invoke line. Bound trace text to avoid another log bomb.
				string trace = thread.IsCastellaValid ? thread.DebugTrace() ?? "" : "";
				if (trace.Length > 4096) trace = trace[..4096];
				throw new LuaState.LuaException($"[{script.LuaPath}] {errorMsg}" + (trace.Length == 0 ? "" : "\n" + trace));
			}
			else
			{
				string errContent = $"[{script.LuaPath}] {e.Message}";
				string? traceback;
				lock (thread)
				{
					traceback = thread.DebugTrace();
				}

				if (traceback != null)
				{
					errContent = errContent + "\nstacktrace:\n" + traceback;
				}

				GetLogger(thread).LogError(script, errContent);
			}
		}
		finally
		{
			// Close already released this run's roots. Registry integers may
			// have been recycled by a restarted script while we were awaiting.
            ParallelLuauScheduler.Forget(resumedPointer, script, runState);
			if (ownedThreadRef.HasValue && ReferenceEquals(script.LuauState, runState))
				ReleaseThreadReference(script, ownedThreadRef.Value);
		}
	}

	public static void RegisterProxy(Type target, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type proxy)
	{
		_gdToProxy[target] = proxy.GetMethod(nameof(IScriptGDObject.FromGDClass), BindingFlags.Public | BindingFlags.Static);
	}

	private static string BuildLog(LuaState lua)
	{
		int n = lua.GetTop();
		string?[] strings = new string?[n];
		for (int i = 0; i < n; i++)
		{
			strings[i] = lua.LauxToString(i + 1);
			lua.Pop(1);
		}
		return string.Join('\t', strings);
	}

	private static int LuaRobloxTypeof(IntPtr pointer)
	{
		LuaState state=LuaState.FromIntPtr(pointer);
		if (state.GetTop() == 0) return state.Error("typeof requires a value");
		if(state.Type(1)==LuaType.UserData) {
			object? value;
			try {value=Singleton.LuaToObject(state,1,false);}
			catch(ArgumentException){state.PushString("userdata");return 1;}
			if(value is Instance or PersistenceScriptObject){state.PushString("Instance");return 1;}
			if(value is RobloxEnumItem){state.PushString("EnumItem");return 1;}
			if(value is RobloxRaycastResult){state.PushString("RaycastResult");return 1;}
			foreach(var entry in RobloxCompatibilityGlobals)if(value!=null&&entry.Type.IsInstanceOfType(value)){state.PushString(entry.Name);return 1;}
		}
		state.PushString(state.TypeOfName(1)); return 1;
	}

	public static int LuaPrint(IntPtr L)
	{
		LuaState lua = LuaState.FromIntPtr(L);
		string logInfo = BuildLog(lua);

		Script script = GetScriptInstance(lua);
		LogDispatcher logger = GetLogger(lua);
		logger.LogInfo(script, logInfo);
		return 0;
	}

	public static int LuaWarn(IntPtr L)
	{
		LuaState lua = LuaState.FromIntPtr(L);
		string logInfo = BuildLog(lua);

		Script script = GetScriptInstance(lua);
		LogDispatcher logger = GetLogger(lua);
		logger.LogWarning(script, logInfo);
		return 0;
	}

	public static int LuaWait(IntPtr L) => LuaWaitCore(L, legacyClock: true);
	private static int LuaTaskWait(IntPtr L) => LuaWaitCore(L, legacyClock: false);

	private static int LuaWaitCore(IntPtr L, bool legacyClock)
	{
		LuaState lua = LuaState.FromIntPtr(L);
		Script script = GetScriptInstance(lua);
		bool returnClock = legacyClock && script.Compatibility;

		double n = lua.IsNumber(1) ? lua.ToNumber(1) : 0;
		if (!double.IsFinite(n))
		{
			lua.Error("wait duration must be finite");
			return 0;
		}
		float duration = (float)Math.Min(n, float.MaxValue);
		bool timedWait = duration > 0;

		TaskCompletionSource<int> tcs = new();

		SetYieldTask(lua, tcs.Task);

		async void RunAsync()
		{
			CancellationToken cancellationToken = TaskCancellation(lua, script);
			Task task = timedWait
				? Globals.Singleton.WaitAsync(duration, cancellationToken)
				: Globals.Singleton.WaitPhysicsFrame();
			Stopwatch sw = Stopwatch.StartNew();
			try
			{
				if (timedWait)
					await task;
				else
					await task.WaitAsync(cancellationToken);
			}
			catch (OperationCanceledException)
			{
				tcs.TrySetResult(0);
				return;
			}

			if (!script.ShouldContinue || lua.IsThreadReset())
			{
				tcs.TrySetResult(0);
				return;
			}

			lua.PushNumber(sw.Elapsed.TotalSeconds);
			if (returnClock) lua.PushNumber((double)script.Root.UpTime);
			tcs.TrySetResult(returnClock ? 2 : 1);
		}

		RunAsync();

		return lua.Yield(0);
	}

	public int LuaTime(IntPtr L)
	{
		LuaState lua = LuaState.FromIntPtr(L);
		Script script = GetScriptInstance(lua);

		PushValueToLua(lua, script.Root.UpTime);

		return 1;
	}

	public int LuaRequire(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);

		object? obj = LuaToObject(state, 1);

		ModuleScript? ms = null;
		string? source = null;
		string chunkName = "";

		if (obj != null && obj is ModuleScript moduleScript)
		{
			ms = GetModuleRuntime(moduleScript);
			source = ms.Source;
			chunkName = moduleScript.LuaPath;
		}

		if (ms == null || source == null)
		{
			return 0;
		}

		Script script = GetScriptInstance(state);
		// A module's state is allocated before its body finishes. Share its
		// initialization outcome with every caller, including runtime errors.
		if (ms.LuauState != null)
		{
			if (ms.CachedLuauResultRef.HasValue)
			{
				state.GetRef(ms.CachedLuauResultRef.Value);
				return 1;
			}
			if (ms.LuauRequireCompletion is { } pending)
				return AwaitRequiredModule(state, ms, pending.Task, chunkName, script);
			return state.Error("Module has no initialization outcome.");
		}

		CheckCanYield(state);
		LuaState co;
		try
		{
			co = InitializeScript(ms);
		}
		catch (Exception ex)
		{
			Close(ms);
			return state.Error(ex.Message);
		}
		co.PushThread();
		int coRef = co.Ref();
		TrackThreadReference(ms, coRef);

		// Sandbox thread
		co.SandboxGlobals();

		// Global to identify if calling from server/client
		bool isClient = script is ClientScript;
		co.PushBoolean(isClient);
		co.SetGlobal("_CLIENT");
		co.PushBoolean(!isClient);
		co.SetGlobal("_SERVER");

		Exception? capturedException1 = null;

		// Try compile
		try
		{
			ms.TryCompile();
		}
		catch (Exception e)
		{
			capturedException1 = e;
		}

		if (capturedException1 != null)
		{
			string error = co.ToString(-1) ?? capturedException1.Message;
			ReleaseThreadReference(ms, coRef);
			Close(ms);
			return state.Error(error);
		}

		Exception? capturedException2 = null;

		// Load source
		try
		{
			co.Load(chunkName, ms.Bytecode!);
		}
		catch (Exception ex)
		{
			capturedException2 = ex;
		}

		// Caught error
		if (capturedException2 != null)
		{
			string error = co.ToString(-1) ?? capturedException2.Message;
			ReleaseThreadReference(ms, coRef);
			Close(ms);
			return state.Error(error);
		}

		// Closing a module must not resume its waiting Lua callers in the
		// middle of tearing down that module's state and registry roots.
		var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
		ms.LuauRequireCompletion = completion;
		return AwaitRequiredModule(state, ms, completion.Task, chunkName, script,
			() => { _ = InitializeRequiredModule(co, coRef, completion, ms); });
	}

	private static async Task InitializeRequiredModule(LuaState co, int coRef, TaskCompletionSource<int> completion, ModuleScript ms)
	{
		LuaState? runState = ms.LuauState;
		try
		{
			// Initialization belongs to the module, not to the first caller's
			// transient coroutine, which can stop while other callers still wait.
			await ResumeThread(co, null, 0, true, threadIsRooted: true);
			if (!ms.ShouldContinue || !ReferenceEquals(ms.LuauState, runState)
				|| !co.IsCastellaValid || co.IsThreadReset())
			{
				completion.TrySetCanceled();
				return;
			}

			int top = co.GetTop();
			if (top > 0)
			{
				co.PushValue(1);
				ms.CachedLuauResultRef = co.Ref();
			}

			// Cached and concurrent callers see the same first module value.
			completion.TrySetResult(top > 0 ? 1 : 0);
		}
		catch (Exception ex)
		{
			completion.TrySetException(ex);
		}
		finally
		{
			if (ReferenceEquals(ms.LuauState, runState))
				ReleaseThreadReference(ms, coRef);
		}
	}

	private static int AwaitRequiredModule(LuaState state, ModuleScript module, Task<int> initialization, string chunkName, Script caller, Action? startInitialization = null)
	{
		CheckCanYield(state);
		LuaState? callerRun = caller.LuauState;
		LuaState? moduleRun = module.LuauState;
		if (callerRun == null || moduleRun == null || caller.LanguageProvider is not LuauProvider provider)
			return state.Error("Module require has no active owner.");
		if (!provider._requireWaitGraph.TryAcquire(new(state.State, callerRun), new(moduleRun.State, moduleRun), out var dependency))
			return state.Error("Cyclic ModuleScript require dependency.");
		var tcs = new TaskCompletionSource<int>();
		try { SetYieldTask(state, tcs.Task); }
		catch { dependency!.Dispose(); throw; }
		CancellationToken cancellation = TaskCancellation(state, caller);
		_ = Complete();
		// Install the caller's yield task before the module body can execute
		// callbacks, while still starting that body in this native callback.
		startInitialization?.Invoke();
		return state.Yield(1);

		bool CallerIsCurrent() => caller.ShouldContinue && ReferenceEquals(caller.LuauState, callerRun)
			&& state.IsCastellaValid && !state.IsThreadReset();
		void CompleteResult(int count) { dependency!.Dispose(); tcs.TrySetResult(count); }
		void CompleteError(Exception error) { dependency!.Dispose(); tcs.TrySetException(error); }
		async Task Complete()
		{
			// Even an already-completed module must not write to the caller's
			// Lua stack until this native callback has returned lua_yield.
			await Task.Yield();
			try
			{
				int count = await initialization.WaitAsync(cancellation);
				if (!CallerIsCurrent()) { CompleteResult(0); return; }
				if (!ReferenceEquals(module.LuauState, moduleRun) || !module.ShouldContinue)
					throw new OperationCanceledException("Module stopped or restarted during require.");
				if (count > 0)
				{
					if (module.CachedLuauResultRef is not int reference)
						throw new InvalidOperationException("Module completed without its cached value.");
					state.GetRef(reference);
				}
				CompleteResult(count);
			}
			catch (Exception ex)
			{
				if (!CallerIsCurrent()) { CompleteResult(0); return; }
				CompleteError(new Exception($"Failure when requiring {chunkName}: {ex.Message}", ex));
			}
			finally { dependency!.Dispose(); }
		}
	}

	public static int LuaSpawn(IntPtr L) => ScheduleTask(L, false);
	public static int LuaDelay(IntPtr L) => ScheduleTask(L, true);

	public static int LuaLoadLibrary(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		string name = state.ToString(1) ?? "";
		state.NewTable();
		if (name.Equals("RbxUtility", StringComparison.OrdinalIgnoreCase))
		{
			state.PushCFunction(LuaLegacyCreateFactory, "RbxUtility.Create");
			state.SetField(-2, "Create");
			state.PushCFunction(LuaLegacyCreateFactory, "RbxUtility.create");
			state.SetField(-2, "create");
			return 1;
		}
		if (name.Equals("RbxGui", StringComparison.OrdinalIgnoreCase))
		{
			state.PushCFunction(LuaLegacyCreateScrollingFrame, "RbxGui.CreateScrollingFrame");
			state.SetField(-2, "CreateScrollingFrame");
			state.PushCFunction(LuaLegacyCreateStyledMessageDialog, "RbxGui.CreateStyledMessageDialog");
			state.SetField(-2, "CreateStyledMessageDialog");
			return 1;
		}
		state.Pop(1);
		state.PushNil();
		state.PushString($"unsupported legacy library: {name}");
		return 2;
	}

	private static int LuaLegacyCreateFactory(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		string className = state.ToString(1) ?? "Instance";
		state.PushString(className);
		state.PushCFunction(LuaLegacyCreateInstance, $"RbxUtility.Create.{className}", 1);
		return 1;
	}

	private static int LuaLegacyCreateInstance(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		Script script = GetScriptInstance(state);
		string className = state.ToString(LuaState.UpValIndex(1)) ?? "Instance";
		Instance? instance = Instance.LegacyNew(script, className);
		if (instance == null) { state.PushNil(); return 1; }
		if (state.IsTable(1)) ApplyLegacyCreateTable(state, 1, instance);
		Singleton.PushValueToLua(state, instance);
		return 1;
	}

	private static void ApplyLegacyCreateTable(LuaState state, int tableIndex, Instance target)
	{
		tableIndex = state.AbsIndex(tableIndex);
		state.PushNil();
		while (state.Next(tableIndex))
		{
			try
			{
				if (state.IsNumber(-2))
				{
					if (Singleton.LuaToObject(state, -1) is Instance child) child.NetworkParent = target;
				}
				else if (state.IsString(-2))
				{
					string key = state.ToString(-2)!;
					PropertyInfo? property = ScriptService.GetScriptPropertyOfName(target.GetType(), key, true);
					if (property?.CanWrite == true)
					{
						object? value = Singleton.LuaToObject(state, -1, convertToGD: false);
						if (value is RobloxEnumItem enumItem && property.PropertyType.IsEnum)
							value = Enum.Parse(property.PropertyType, enumItem.Name, true);
						property.SetValue(target, value);
					}
				}
			}
			catch (Exception exception)
			{
				PT.PrintWarn($"RbxUtility.Create could not assign {target.LegacyClassName}: {exception.Message}");
			}
			state.Pop(1);
		}
	}

	private static int LuaLegacyCreateScrollingFrame(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		Script script = GetScriptInstance(state);
		Instance frame = Instance.LegacyNew(script, "Frame")!;
		frame.Name = "ScrollFrame";
		Instance up = Instance.LegacyNew(script, "TextButton")!;
		up.Name = "ScrollUp";
		Instance down = Instance.LegacyNew(script, "TextButton")!;
		down.Name = "ScrollDown";
		Singleton.PushValueToLua(state, frame);
		Singleton.PushValueToLua(state, up);
		Singleton.PushValueToLua(state, down);
		Singleton.PushValueToLua(state, new PTFunction(_ => Task.FromResult<object?[]>([])));
		return 4;
	}

	private static int LuaLegacyCreateStyledMessageDialog(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		Script script = GetScriptInstance(state);
		Instance dialog = Instance.LegacyNew(script, "Frame")!;
		dialog.Name = "MessageDialog";
		Instance title = Instance.LegacyNew(script, "TextLabel", dialog)!;
		title.Name = state.ToString(1) ?? "Title";
		Instance message = Instance.LegacyNew(script, "TextLabel", dialog)!;
		message.Name = state.ToString(2) ?? "Message";
		Singleton.PushValueToLua(state, dialog);
		return 1;
	}


	public int LuaPCall(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		Script script = GetScriptInstance(state);
		if (IsYieldRestricted(state)) return LuaPCallRestricted(state);
		CheckCanYield(state);
		if (!state.IsFunction(1))
		{
			state.Error("pcall requires a function");
			return 0;
		}

		int nargs = state.GetTop() - 1;

		state.PushValue(1);
		int funcRef = state.Ref();
		TrackThreadReference(script, funcRef);
		LuaState co = NewThread(state);

		int coRef = state.Ref();
		TrackThreadReference(script, coRef);

		state.GetRef(funcRef);
		state.XMove(co, 1);

		// Move arguments onto the coroutine stack
		if (nargs > 0)
		{
			for (int i = 2; i <= nargs + 1; i++)
			{
				state.PushValue(i);
			}
			state.XMove(co, nargs);
		}

		// Start the protected body now, just like coroutine.resume. Delaying it
		// until the next frame loses event subscriptions installed by the body.
		LuaState? runState = script.LuauState;
		if (runState == null || !_requireWaitGraph.TryAcquire(new(state.State, runState), new(co.State, runState), out var dependency))
		{
			ReleaseThreadReference(script, funcRef);
			ReleaseThreadReference(script, coRef);
			return state.Error("Cyclic protected-call dependency.");
		}
		TaskCompletionSource<int> tcs = new();
		IDisposable? childCancellation = null;
		bool continuationOwnsResources = false;
		try
		{
			childCancellation = InheritTaskCancellation(co, TaskCancellation(state, script));
			CancellationToken protectedCallCancellation = TaskCancellation(co, script);
			Task execution = ResumeThread(co, state, nargs, true, threadIsRooted: true);
			// A completed protected call must not introduce a scheduler turn.
			// A raw coroutine.yield can also complete ResumeThread's task, so
			// retain the existing suspended path when the child is still yielded.
			if (execution.IsCompleted && (!co.IsCastellaValid || co.Status() != LuaStatus.Yield))
				return CompleteSynchronousPCall(co, state, execution, script, runState, protectedCallCancellation);
			SetYieldTask(state, tcs.Task);
			_ = HandlePCallAsync(co, state, funcRef, coRef, execution, tcs, script, runState, dependency!, childCancellation, protectedCallCancellation);
			continuationOwnsResources = true;
		}
		finally
		{
			if (!continuationOwnsResources)
			{
				childCancellation?.Dispose();
				dependency!.Dispose();
				if (ReferenceEquals(script.LuauState, runState))
				{
					ReleaseThreadReference(script, funcRef);
					ReleaseThreadReference(script, coRef);
				}
			}
		}

		return state.Yield(2);
	}

	private async Task HandlePCallAsync(LuaState co, LuaState state, int funcRef, int coRef, Task execution, TaskCompletionSource<int> tcs, Script script, LuaState? runState, RequireWaitGraph.EdgeLease dependency, IDisposable childCancellation, CancellationToken protectedCallCancellation)
	{
		void CompleteResult(int count) { dependency.Dispose(); tcs.TrySetResult(count); }
		// The body may finish synchronously, but its results belong on the
		// parent stack only after the native callback has returned lua_yield.
		await Task.Yield();
		try
		{
			await execution;
			protectedCallCancellation.ThrowIfCancellationRequested();
			if (!script.ShouldContinue || !ReferenceEquals(script.LuauState, runState)
				|| !state.IsCastellaValid || state.IsThreadReset() || !co.IsCastellaValid)
			{
				CompleteResult(0);
				return;
			}
			int nresults = co.GetTop();
			PushValueToLua(state, true);
			if (nresults > 0)
			{
				co.XMove(state, nresults);
			}
			CompleteResult(1 + nresults);
		}
		catch (Exception ex)
		{
			if (!script.ShouldContinue || !ReferenceEquals(script.LuauState, runState)
				|| !state.IsCastellaValid || state.IsThreadReset())
			{ CompleteResult(0); return; }
			PushValueToLua(state, false);
			PushValueToLua(state, ex.InnerException?.Message ?? ex.Message);
			CompleteResult(2);
		}
		finally
		{
			childCancellation.Dispose();
			dependency.Dispose();
			if (ReferenceEquals(script.LuauState, runState))
			{
				ReleaseThreadReference(script, funcRef);
				ReleaseThreadReference(script, coRef);
			}
		}
	}

	public static int LuaTick(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		state.PushNumber((double)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds);
		return 1;
	}

	public static int LuaCoroutineResume(IntPtr L)
	{
		LuaState lua = LuaState.FromIntPtr(L);

		if (!lua.IsThread(1))
		{
			return lua.Error("coroutine.resume requires a thread");
		}

		LuaState thread = lua.ToThread(1);
		int narg = lua.GetTop() - 1;
		lua.XMove(thread, narg);

		LuaStatus status = ResumeThreadDirect(thread, lua, narg, out ThreadData? threadData);

		if (status == LuaStatus.OK || status == LuaStatus.Break)
		{
			lua.PushBoolean(true);

			int nresults = thread.GetTop();
			if (nresults > 0)
			{
				thread.XMove(lua, nresults);
			}

			return 1 + nresults;
		}
		else if (status == LuaStatus.Yield)
		{
			if (threadData.HasValue)
			{
				Script? script = GetScriptInstance(lua);
				if (script == null) return lua.Error("coroutine.resume has no active script context");
				lua.PushValue(1);
				int threadRef = lua.Ref();
				TrackThreadReference(script, threadRef);
				_ = HandleYieldTaskAsync(thread, threadData.Value.Task, threadRef, script);
				lua.PushBoolean(true);
				return 1;
			}
			else
			{
				lua.PushBoolean(true);

				int nresults = thread.GetTop();
				if (nresults > 0)
				{
					thread.XMove(lua, nresults);
				}

				return 1 + nresults;
			}
		}
		else
		{
			string errorMessage = thread.ToString(-1)!;
			lua.PushBoolean(false);
			lua.PushString(errorMessage);

			return 2;
		}
	}

	public static int LuaCoroutineWrap(IntPtr L)
	{
		LuaState lua = LuaState.FromIntPtr(L);

		if (!lua.IsFunction(1))
		{
			return lua.Error("coroutine.wrap requires a function");
		}

		LuaState newThread = NewThread(lua);
		lua.PushValue(1);
		lua.XMove(newThread, 1);

		lua.PushCFunction(AuxCoroutineWrap, n: 1);

		return 1;
	}

	private static int AuxCoroutineWrap(IntPtr L)
	{
		LuaState lua = LuaState.FromIntPtr(L);

		LuaState thread = lua.ToThread(LuaState.UpValIndex(1));
		int narg = lua.GetTop();
		lua.XMove(thread, narg);

		LuaStatus status = ResumeThreadDirect(thread, lua, narg, out ThreadData? threadData);

		if (status == LuaStatus.OK || status == LuaStatus.Break)
		{
			int nresults = thread.GetTop();
			if (nresults > 0)
			{
				thread.XMove(lua, nresults);
			}

			return nresults;
		}
		else if (status == LuaStatus.Yield)
		{
			if (threadData.HasValue)
			{
				Script? script = GetScriptInstance(lua);
				if (script == null) return lua.Error("coroutine.wrap has no active script context");
				lua.PushValue(LuaState.UpValIndex(1));
				int threadRef = lua.Ref();
				TrackThreadReference(script, threadRef);
				_ = HandleYieldTaskAsync(thread, threadData.Value.Task, threadRef, script);
				return 0;
			}
			else
			{
				int nresults = thread.GetTop();
				if (nresults > 0)
				{
					thread.XMove(lua, nresults);
				}

				return nresults;
			}
		}
		else
		{
			return lua.Error(thread.ToString(-1)!);
		}
	}

	private static LuaStatus ResumeThreadDirect(LuaState thread, LuaState from, int narg, out ThreadData? threadData)
	{
		LuaStatus status;
		if (thread.CastellaPool is { } castellaPool)
		{
			using var execution = castellaPool.Root.EnterExecution();
			status = ParallelLuauScheduler.ResumeSerial(thread, from, narg);
		}
		else status = ParallelLuauScheduler.ResumeSerial(thread, from, narg);

		if (status == LuaStatus.Yield)
		{
			threadData = GetThreadData(thread);
		}
		else
		{
			threadData = null;
		}

		return status;
	}

	private static async Task HandleYieldTaskAsync(LuaState thread, Task<int> initialTask, int threadRef, Script script)
	{
		LuaState? runState = script.LuauState;
		CancellationToken cancellation = TaskCancellation(thread, script);
		try
		{
			// A signal/WaitForChild task can outlive its script indefinitely.
			// Release this continuation when its owning run is cancelled too.
			int narg = await initialTask.WaitAsync(cancellation);
			if (ReferenceEquals(script.LuauState, runState) && script.ShouldContinue && thread.IsCastellaValid && !thread.IsThreadReset())
				await ResumeThread(thread, null, narg, false, threadIsRooted: true);
		}
		catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
		finally
		{
			if (ReferenceEquals(script.LuauState, runState))
				ReleaseThreadReference(script, threadRef);
		}
	}

#if DEBUG
	public static int LuaDMTestQuit(IntPtr L)
	{
		LuaState lua = LuaState.FromIntPtr(L);

		if (!lua.IsNumber(1))
		{
			return lua.Error("quit requires an exit code");
		}

		Globals.Singleton.Quit(force: true, code: (int)lua.ToNumber(1));

		return 0;
	}

#endif

	public static void SetYieldTask(LuaState state, Task<int> tsk)
	{
		CheckCanYield(state);
		ThreadData thread = GetThreadData(state, true) ?? new();
		thread.Task = tsk;
		SetThreadData(state, thread);
	}

	public static void SetYieldTaskSource(LuaState state, TaskCompletionSource<int> tsk)
	{
		CheckCanYield(state);
		ThreadData thread = GetThreadData(state, true) ?? new();
		thread.TaskSource = tsk;
		thread.Task = tsk.Task;
		SetThreadData(state, thread);
	}

	public static TaskCompletionSource<int>? GetYieldTaskSource(LuaState state)
	{
		ThreadData? thread = GetThreadData(state, false);
		if (thread == null) return null;
		return thread.Value.TaskSource;
	}

	private static void SetThreadData(LuaState state, ThreadData threadData)
	{
		IntPtr prior = state.GetThreadData();
		if (prior != IntPtr.Zero) state.ClearCastellaThreadData();
		GCHandle handle = Castella.Allocate(threadData, "thread-data", state.CastellaPool);
		IntPtr ptr = GCHandle.ToIntPtr(handle);
		try { state.SetThreadData(ptr); }
		catch { Castella.Free(handle); throw; }
	}

	private static ThreadData? GetThreadData(LuaState state, bool freeHandle = true)
	{
		IntPtr ptr = state.GetThreadData();
		if (ptr == IntPtr.Zero)
			return null;

		GCHandle handle = GCHandle.FromIntPtr(ptr);
		ThreadData task = (ThreadData)handle.Target!;
		if (freeHandle) state.ClearCastellaThreadData();

		return task;
	}

	public void PushValueToLua(LuaState state, object? value)
	{
		// TODO: Refactor this so it's not one gazillion if-elses
		if (value == null)
		{
			state.PushNil();
		}
		else if (value is RobloxBinaryString binaryString)
		{
			state.PushStringBytes(binaryString.Bytes);
		}
		else if (value is string strVal)
		{
			state.PushString(strVal);
		}
		else if (value is int intVal)
		{
			state.PushNumber(intVal);
		}
		else if (value is uint uintVal)
		{
			state.PushNumber(uintVal);
		}
		else if (value is ulong ulongVal)
		{
			state.PushNumber(ulongVal);
		}
		else if (value is long longVal)
		{
			state.PushNumber(longVal);
		}
		else if (value is double dblVal)
		{
			state.PushNumber(dblVal);
		}
		else if (value is decimal decimalVal)
		{
			state.PushNumber((double)decimalVal);
		}
		else if (value is float flVal)
		{
			state.PushNumber(flVal);
		}
		else if (value is bool boolVal)
		{
			state.PushBoolean(boolVal);
		}
		else if (value is byte[] byteArrayVal)
		{
			state.PushBuffer(byteArrayVal);
		}
		else if (value.GetType().IsEnum) // Handle enums
		{
			Type valType = value.GetType();
			Type underlyingType = Enum.GetUnderlyingType(valType);
			object numericValue = Convert.ChangeType(value, underlyingType);
			int enumVal = Convert.ToInt32(numericValue);

			PushEnum(state, valType, enumVal);
		}
		else if (value is IDictionary<string, object> dict) // Handle string key Dictionaries
		{
			state.NewTable();
			foreach ((string key, object val) in dict)
			{
				state.PushString(key);
				PushValueToLua(state, val);
				state.SetTable(-3);
			}
		}
		else if (value is IDictionary<object, object> odict) // Handle Dictionaries
		{
			state.NewTable();
			foreach ((object key, object val) in odict)
			{
				PushValueToLua(state, key);
				PushValueToLua(state, val);
				state.SetTable(-3);
			}
		}
		else if (value is IScriptObject sc) // Handle script objects
		{
			PushCSClass(state, sc);
		}
		else if (_gdToProxy.TryGetValue(value.GetType(), out MethodInfo? fromGDClass)) // Handle proxies
		{
			IScriptObject? proxy = fromGDClass?.Invoke(null, [value]) as IScriptObject
								   ?? value as IScriptObject;

			if (proxy != null)
				PushCSClass(state, proxy);
			else
				state.PushNil();
		}
		else if (value is IEnumerable enumerable) // Handle arrays/lists
		{
			state.NewTable();
			int tableIndex = state.GetTop();

			int index = 1;
			foreach (object? item in enumerable)
			{
				state.PushInteger(index);
				PushValueToLua(state, item);
				state.SetTable(tableIndex);
				index++;
			}
		}
		else // Fallback for unsupported types
		{
			GD.PushError("PushValueToLua Unsupported type: ", value.GetType());
			state.PushNil();
		}
	}

	public static void DebugShowStack(LuaState lua)
	{
		int top = lua.GetTop();
		PT.Print($"Debug stack {top} ---");

		for (int i = -2; i <= top; i++)
		{
			LuaType t = lua.Type(i);
			PT.Print($"[{i}] {lua.Type(i)} {lua.TypeName(i)}");
			if (t == LuaType.String)
			{
				PT.Print("CONTENT: ", lua.ToString(i));
			}
			else if (t == LuaType.UserData)
			{
				PT.Print("CONTENT: ", lua.ToUserData(i));
			}
		}
	}

	public object? LuaToObject(LuaState state, int index, bool convertToGD = true, bool getAsFunction = false)
	{
		return LuaToObjectInternal(state, index, convertToGD, getAsFunction);
	}

	internal object? LuaToObjectInternal(LuaState state, int index, bool convertToGD = true, bool getAsFunction = false, HashSet<IntPtr> visitedTables = null!)
	{
		LuaType type = state.Type(index);
		if (type == LuaType.Number) return state.ToNumber(index);
		if (type == LuaType.String) return state.ToString(index);
		if (type == LuaType.Boolean) return state.ToBoolean(index);
		if (type == LuaType.UserData)
		{
			if (state.ObjLen(index) < IntPtr.Size)
				throw new ArgumentException("Opaque Lua userdata cannot cross the managed API boundary.");
			IntPtr ptr = state.ToUserData(index);
			if (ptr == IntPtr.Zero)
			{
				GD.PushError("Pointer null");
				return null;
			}
			IntPtr handlePtr = Marshal.ReadIntPtr(ptr);

			// Only our own userdata contains a managed handle. Native newproxy
			// tokens must never be interpreted as an arbitrary GCHandle address.
			if (!_ptrToObject.TryGetValue(handlePtr, out object? obj))
				throw new ArgumentException("Lua userdata has no managed API object.");

			if (obj is IScriptGDObject gdData && convertToGD)
			{
				return gdData.ToGDClass();
			}

			if (obj is IScriptObject data)
			{
				return data;
			}

			// Handle enum
			if (obj is int i)
			{
				return i;
			}
		}
		else if (type == LuaType.Function && getAsFunction) // PTFunction
		{
			Script script = GetScriptInstance(state);

			state.PushValue(index);
			int funcRef = state.Ref();
			script.LuauFunctionReferences.Add(funcRef);

			LuaState mainState = script.LuauState ?? throw new Exception("INTERNAL BUG: No main thread");

			PTFunction? del = null;
			del = new(async (args) =>
			{
				bool ownerStateMatches = ReferenceEquals(script.LuauState, mainState);
				bool ownerScriptRunnable = script.ShouldContinue;
				bool ownerStateValid = mainState.IsCastellaValid;
				bool? ownerThreadReset = ownerStateValid ? mainState.IsThreadReset() : null;
				// A completed owner coroutine can be in Luau's reset/empty-stack
				// state while its script and exported host callbacks remain active.
				// The callback itself runs on a fresh child coroutine below; owner
				// liveness is established by script state identity and ShouldContinue.
				if (!ownerStateMatches || !ownerScriptRunnable || !ownerStateValid)
					throw new InvalidOperationException($"Callback owner '{script.LuaPath}' is not runnable; refusing to return a fabricated nil result. "
						+ $"sameState={ownerStateMatches}, shouldContinue={ownerScriptRunnable}, stateValid={ownerStateValid}, rootThreadReset={ownerThreadReset}.");

				LuaState co;
				int coRef = 0;
				IDisposable? callbackCancellation = null;

				try
				{
				lock (mainState)
				{
					co = NewThread(mainState);
					coRef = mainState.Ref();
					TrackThreadReference(script, coRef);

					mainState.GetRef(funcRef);
					mainState.XMove(co, 1);

					foreach (object? arg in args)
					{
						PushValueToLua(co, arg);
					}
				}

					// A stored callback can outlive the coroutine that assigned it.
					// It is entered from the host, not from that captured raw pointer.
					// Its caller and defining script independently own cancellation.
					callbackCancellation = InheritTaskCancellation(co, HostCallCancellation());
					CancellationToken callbackToken = TaskCancellation(co, script);
					using var restriction = del!.ForbidYield ? RestrictYield(co) : null;
					await ResumeThread(co, null, args.Length, true, threadIsRooted: true, forbidYield: del.ForbidYield);
					callbackToken.ThrowIfCancellationRequested();
					bool callbackOwnerMatches = ReferenceEquals(script.LuauState, mainState);
					bool callbackOwnerRunnable = script.ShouldContinue;
					bool callbackOwnerStateValid = mainState.IsCastellaValid;
					bool callbackThreadValid = co.IsCastellaValid;
					if (!callbackOwnerMatches || !callbackOwnerRunnable || !callbackOwnerStateValid || !callbackThreadValid)
						throw new OperationCanceledException($"Callback owner stopped or restarted while awaiting its result. "
							+ $"sameState={callbackOwnerMatches}, shouldContinue={callbackOwnerRunnable}, ownerStateValid={callbackOwnerStateValid}, callbackStateValid={callbackThreadValid}.");
					int top = co.GetTop();
					List<object?> returnArgs = [];

					if (top > 0)
					{
						for (int i = 1; i <= top; i++)
						{
							if (del.ForbidYield) ValidatePersistenceUtf8(co, i);
							returnArgs.Add(del.ForbidYield?LuaToPersistenceObject(co,i):LuaToObject(co, i));
						}
					}
					return [.. returnArgs];
				}
				catch
				{
					throw;
				}
				finally
				{
					callbackCancellation?.Dispose();
					if (coRef != 0 && ReferenceEquals(script.LuauState, mainState))
						ReleaseThreadReference(script, coRef);
				}
			})
			{
				LangProvider = this,
				ReleaseRoot = OwnFunctionReference(state, funcRef)
			};

			return del;
		}
		else if (type == LuaType.Function && !getAsFunction) // PTCallback
		{
			IntPtr funcPtr = state.ToPointer(index);
			LuaState ownerState = GetScriptInstance(state).LuauState
				?? throw new InvalidOperationException("Callback owner is not active.");
			if (_ptrToCallback.TryGetValue((funcPtr, ownerState), out PTCallbackData cached))
			{
				return cached.Callback;
			}

			return BuildStoredCallback(state, index, parallel: false, cache: true);
		}
		else if (type == LuaType.Table) // Tables
		{
			visitedTables ??= [];
			IntPtr tablePtr = state.ToPointer(index);

			if (!visitedTables.Add(tablePtr))
			{
				// Circular reference, return null
				return null;
			}

			try
			{
				int absindex = state.AbsIndex(index);
				int startTop = state.GetTop();

				Dictionary<int, object?>? intKeyed = null;
				Dictionary<object, object?>? otherKeyed = null;
				int maxIndex = 0;
				state.PushNil(); // first key
				try
				{
					while (state.Next(absindex))
					{
						try
						{
							if (state.IsNumber(-2))
							{
								double n = state.ToNumber(-2);
								int intKey = (int)n;
								if (intKey >= 1 && Math.Abs(n - intKey) < 1e-10)
								{
									intKeyed ??= new Dictionary<int, object?>();
									intKeyed[intKey] = LuaToObjectInternal(state, -1, convertToGD, false, visitedTables);
									if (intKey > maxIndex) maxIndex = intKey;
								}
								else
								{
									otherKeyed ??= new Dictionary<object, object?>();
									otherKeyed[LuaToObjectInternal(state, -2, convertToGD, false, visitedTables) ?? ""]
										= LuaToObjectInternal(state, -1, convertToGD, false, visitedTables);
								}
							}
							else
							{
								otherKeyed ??= new Dictionary<object, object?>();
								otherKeyed[LuaToObjectInternal(state, -2, convertToGD, false, visitedTables) ?? ""]
									= LuaToObjectInternal(state, -1, convertToGD, false, visitedTables);
							}
						}
						finally
						{
							state.Pop(1);
						}
					}
				}
				catch
				{
					// Clean up stack on error
					state.SetTop(startTop);
					throw;
				}

				// Finalize if it's array or dictionary
				int intCount = intKeyed?.Count ?? 0;
				int otherCount = otherKeyed?.Count ?? 0;
				if (otherCount == 0 && intCount > 0)
				{
					object?[] array = new object?[maxIndex];
					foreach ((int key, object? val) in intKeyed!)
					{
						array[key - 1] = val;
					}
					return array;
				}
				else
				{
					if (intCount == 0)
						return otherKeyed ?? new Dictionary<object, object?>();
					if (otherCount == 0)
					{
						Dictionary<object, object?> result = new(intCount);
						foreach ((int key, object? val) in intKeyed!)
						{
							result[key] = val;
						}
						return result;
					}
					Dictionary<object, object?> dict = new(intCount + otherCount);
					foreach ((int key, object? val) in intKeyed!)
					{
						dict[key] = val;
					}
					foreach ((object key, object? val) in otherKeyed!)
					{
						dict[key] = val;
					}
					return dict;
				}
			}
			finally
			{
				// Allow this table to be visited again via a different path
				visitedTables.Remove(tablePtr);
			}
		}
		else if (type == LuaType.Buffer)
		{
			return state.ToBuffer(index);
		}
		return null;
	}

	private PTCallback BuildStoredCallback(LuaState state, int index, bool parallel, bool cache)
	{
		IntPtr funcPtr = state.ToPointer(index);
		Script script = GetScriptInstance(state);

		state.PushValue(index);
		int funcRef = state.Ref();

		LuaState mainState = script.LuauState ?? throw new Exception("INTERNAL BUG: No main thread");

		LuaState handler = NewThread(mainState);
		int handlerRef = mainState.Ref();

		async Task InvokeStoredCallback(object?[] args,CallbackInvocation invocation)
		{
			if (!ReferenceEquals(script.LuauState, mainState) || !script.ShouldContinue
				|| !mainState.IsCastellaValid) return;

			LuaState co;
			int coRef = 0;

			try
			{
				co = NewThread(handler);
				coRef = handler.Ref();
				TrackThreadReference(script, coRef);

				handler.GetRef(funcRef);
				handler.XMove(co, 1);

				foreach (object? arg in args)
				{
					PushValueToLua(co, arg);
				}

				if (parallel) ParallelLuauScheduler.MarkParallel(co);
				invocation.Thread=co;
				await ResumeThread(co, null, args.Length, threadIsRooted: true);
			}
			finally
			{
				invocation.Thread=null;
				if (coRef != 0 && ReferenceEquals(script.LuauState, mainState))
					ReleaseThreadReference(script, coRef);
			}
		}
		PTCallback del = null!;
		del = new(args => {
			var invocation=new CallbackInvocation(script);
			Task callbackTask = InvokeStoredCallback(args, invocation);
			TrackCallback(callbackTask, invocation);
			del.TrackInvocation(callbackTask);
		})
		{
			LangProvider = this,
			FromScript = script
		};

		PTCallbackData data = new()
		{
			RefID = funcRef,
			HandlerRefID = handlerRef,
			FuncPtr = funcPtr,
			Callback = del,
			State = mainState
		};

		if (cache) _ptrToCallback[(funcPtr, mainState)] = data;
		_callbackToData[del] = data;
		if (cache) script.LuauFunctionPointers.Add(funcPtr);

		return del;
	}

	internal PTCallback CloneParallelCallback(PTCallback callback)
	{
		if (!_callbackToData.TryGetValue(callback, out var data) || callback.Disposed)
			throw new InvalidOperationException("Parallel callback is not a live Lua function");
		var state = data.State;
		state.GetRef(data.RefID);
		try { return BuildStoredCallback(state, -1, parallel: true, cache: false); }
		finally { state.Pop(1); }
	}

	public void PushCSClass(LuaState lua, IScriptObject obj)
	{
		PushCSClassInternal(lua, obj, null);
	}

	public void PushCSClass(LuaState lua, [DynamicallyAccessedMembers(DynamicallyAccessedTypes)] Type type)
	{
		PushCSClassInternal(lua, null, type);
	}

	public void PushEnumTable(LuaState lua, Type specifyType)
	{
		lua.NewTable();
		foreach ((string item, int value) in GetEnumEntries(specifyType))
		{
			PushEnum(lua, specifyType, value);
			lua.SetField(-2, item);
		}
	}

	private static (string Name, int Value)[] GetEnumEntries(Type enumType)
	{
		if (_enumEntriesCache.TryGetValue(enumType, out (string Name, int Value)[]? cached)) return cached;
		string[] names = Enum.GetNames(enumType);
		(string Name, int Value)[] entries = new (string Name, int Value)[names.Length];
		for (int i = 0; i < names.Length; i++)
			entries[i] = (names[i], Convert.ToInt32(Enum.Parse(enumType, names[i])));
		_enumEntriesCache.Add(enumType, entries);
		return entries;
	}

	private static void GarbageCollect(IntPtr ud)
	{
		IntPtr handlePtr = Marshal.ReadIntPtr(ud);
		if (handlePtr == IntPtr.Zero) return;

		_ptrToObject.TryRemove(handlePtr, out _);

		GCHandle handle = GCHandle.FromIntPtr(handlePtr);
		if (handle.IsAllocated) { Castella.Free(handle); Marshal.WriteIntPtr(ud, IntPtr.Zero); }
	}

	private void PushEnumMetatable(LuaState lua, Type type)
	{
		// doubles as both the metatable AND the value cache for the enum

		if (!lua.NewMetaTable(GetEnumMetatableKey(type))) return; // metatable already exists

		int toStringFunc(IntPtr L)
		{
			LuaState state = LuaState.FromIntPtr(L);

			object? val = LuaToObject(state, 1);

			if (val is int i)
			{
				state.PushString(type.Name + "." + (Enum.GetName(type, i) ?? ""));
			}
			else
			{
				state.PushString(type.Name);
			}

			return 1;
		}

		int safeToStringFunc(IntPtr L)
		{
			Exception? caughtException;

			try
			{
				return toStringFunc(L);
			}
			catch (Exception ex)
			{
				caughtException = ex;
			}

			if (caughtException != null)
			{
				LuaState state = LuaState.FromIntPtr(L);
				return state.Error(caughtException.InnerException?.Message ?? caughtException.Message);
			}

			return 0;
		}

		lua.PushCFunction(safeToStringFunc, "__tostring");
		lua.SetField(-2, "__tostring");

		lua.PushBoolean(false);
		lua.SetField(-2, "__metatable");
	}

	public void PushEnum(LuaState lua, Type type, int value)
	{
		PushEnumMetatable(lua, type);
		lua.RawGetInteger(-1, value);
		if (lua.IsNil(-1))
		{
			lua.Pop(1); // pop nil

			PushNewUserdata(lua, value);
			lua.PushValue(-2); // copy metatable
			lua.SetMetaTable(-2); // pop copy of metatable

			lua.PushValue(-1); // copy userdata
			lua.RawSetInteger(-3, value); // pop copy of userdata
		}
		lua.Remove(-2); // pop metatable
	}

	private static string GetRegKeyFromObj(object obj)
	{
		return _objectIDS.GetValue(
			obj,
			_ => "__userdata_" + Interlocked.Increment(ref _nextObjectID)
		);
	}

	private void PushCSClassInternal(LuaState lua, IScriptObject? obj, [DynamicallyAccessedMembers(DynamicallyAccessedTypes)] Type? specifyType = null)
	{
		if (!lua.IsAlive)
		{
			PT.PrintErr("LuaState state is dead");
			return;
		}

		object objKey = (object?)obj ?? specifyType!;
		Type type = specifyType ?? obj!.GetType();
		bool isValueType = type.IsValueType || typeof(IScriptGDObject).IsAssignableFrom(type);

		if (!isValueType)
		{
			// Non-value types, check weak cache
			string regKey = GetRegKeyFromObj(objKey);
			if (GetFromWeakCache(lua, regKey))
				return;

			PushNewUserdata(lua, objKey);
			ApplyMetatable(lua, type);
			SetInWeakCache(lua, regKey);
		}
		else
		{
			// Value types, push fresh userdata but reuse metatable
			PushNewUserdata(lua, objKey);
			ApplyMetatable(lua, type);
		}

		// Explicit collection requests are coalesced and serviced at the frame boundary.
		if (++_allocsSinceLastGC >= GCStepThreshold)
		{
			_castella.Authority.Request(_castella.Domain, Casserole.RequestReason.Allocation);
			_allocsSinceLastGC = 0;
		}
	}

	private static void PushNewUserdata(LuaState lua, object objKey)
	{
		// Luau checks its GC before allocating userdata. Let it release dead
		// handles before acquiring another slot in the managed ownership ledger.
		IntPtr userdataPtr = lua.NewUserDataDTor((UIntPtr)IntPtr.Size, GarbageCollect);
		Marshal.WriteIntPtr(userdataPtr, IntPtr.Zero);
		GCHandle handle;
		try { handle = Castella.Allocate(objKey, "userdata-object", lua.CastellaPool); }
		catch (InvalidOperationException error) when (error.Message == "Lease capacity exhausted")
		{
			string types = string.Join(",", _ptrToObject.Values.GroupBy(value => value.GetType().Name)
				.OrderByDescending(group => group.Count()).Take(12).Select(group => group.Key + "=" + group.Count()));
			throw new InvalidOperationException($"Lease capacity exhausted; userdata={_ptrToObject.Count}; types={types}");
		}
		IntPtr handlePtr = GCHandle.ToIntPtr(handle);
		try
		{
			if (!_ptrToObject.TryAdd(handlePtr, objKey)) throw new InvalidOperationException("Duplicate native userdata handle");
			Marshal.WriteIntPtr(userdataPtr, handlePtr);
		}
		catch { _ptrToObject.TryRemove(handlePtr, out _); Castella.Free(handle); throw; }
	}

	private void ApplyMetatable(LuaState lua, [DynamicallyAccessedMembers(DynamicallyAccessedTypes)] Type type)
	{
		string metatableKey = GetMetatableKey(type);

		lua.GetField(LuaState.LUA_REGISTRYINDEX, metatableKey);
		if (lua.Type(-1) == LuaType.Nil)
		{
			lua.Pop(1);
			lua.NewTable();

			LuaMetatable metatable = new()
			{
				Lua = lua,
				TargetType = type,
				LangProvider = this,
			};

			metatable.RegisterMetamethods();

			if (!metatable.HasCustomIndex)
			{
				lua.PushCFunction(metatable.IndexWrapper, "__index", parallelCallback:
					type.IsAssignableTo(typeof(Instance)) ? ParallelWorldReads.Index : null);
				lua.SetField(-2, "__index");
			}

			if (!metatable.HasCustomNewIndex)
			{
				lua.PushCFunction(metatable.NewIndexWrapper, "__newindex");
				lua.SetField(-2, "__newindex");
			}

			if (!metatable.HasToString)
			{
				lua.PushCFunction(metatable.ToString, "__tostring");
				lua.SetField(-2, "__tostring");
			}

			lua.PushCFunction(metatable.NameCallWrapper, "__namecall", parallelCallback:
				type.IsAssignableTo(typeof(Instance)) ? ParallelWorldReads.NameCall : null);
			lua.SetField(-2, "__namecall");

			lua.PushString(ProcessTypeName(type));
			lua.SetField(-2, "__type");

			lua.PushBoolean(false);
			lua.SetField(-2, "__metatable");

			// Store in metatable cache
			lua.PushValue(-1);
			lua.SetField(LuaState.LUA_REGISTRYINDEX, metatableKey);
		}

		lua.SetMetaTable(-2);
	}

	private static string GetMetatableKey(Type type)
	{
		if (_metatableKeyCache.TryGetValue(type, out string? key)) return key;
		key = "__metatable_" + type.Name;
		_metatableKeyCache.Add(type, key);
		return key;
	}

	private static string GetEnumMetatableKey(Type type)
	{
		if (_enumMetatableKeyCache.TryGetValue(type, out string? key)) return key;
		key = "__enum_" + type.Name;
		_enumMetatableKeyCache.Add(type, key);
		return key;
	}

	private static string ProcessTypeName(Type type)
	{
		if(type==typeof(Polytoria.Compatibility.Roblox.RobloxVector3int16))return "Vector3int16";
		if(type==typeof(RobloxPhysicalProperties))return "PhysicalProperties";
		if(type==typeof(Polytoria.Compatibility.Roblox.RobloxRegion3int16))return "Region3int16";
		if (type.IsAssignableTo(typeof(IScriptGDObject)))
		{
			return type.Name.TrimPrefix("PT");
		}
		return type.Name;
	}

	public void FreePTCallback(PTCallback action)
	{
		if (_callbackToData.Remove(action, out PTCallbackData callbackData))
		{
			LuaState lua = callbackData.State;
			if (lua.IsCastellaValid)
			{
				lua.Unref(callbackData.RefID);
				lua.Unref(callbackData.HandlerRefID);
			}
			var key = (callbackData.FuncPtr, callbackData.State);
			if (_ptrToCallback.TryGetValue(key, out var cached) && ReferenceEquals(cached.Callback, action))
			{
				_ptrToCallback.Remove(key);
				if (callbackData.Callback.FromScript is { } owner && ReferenceEquals(owner.LuauState, callbackData.State))
					owner.LuauFunctionPointers.Remove(callbackData.FuncPtr);
			}
		}
	}

	public static void InitializeCache(LuaState lua)
	{
		lua.NewTable();

		lua.NewTable();
		lua.PushString("v");
		lua.SetField(-2, "__mode"); // Set __mode = "v"

		lua.SetMetaTable(-2);

		lua.SetField(LuaState.LUA_REGISTRYINDEX, WeakUserdataCache);
	}

	private static bool GetFromWeakCache(LuaState lua, string regKey)
	{
		lua.GetField(LuaState.LUA_REGISTRYINDEX, WeakUserdataCache);

		lua.GetField(-1, regKey);

		if (lua.Type(-1) != LuaType.Nil)
		{
			lua.Replace(-2);
			return true;
		}

		lua.Pop(2);
		return false;
	}

	private static void SetInWeakCache(LuaState lua, string regKey)
	{
		lua.GetField(LuaState.LUA_REGISTRYINDEX, WeakUserdataCache);
		lua.PushValue(-2);
		lua.SetField(-2, regKey);
		lua.Pop(1);
	}

	private static void SetGlobalTablePtr<T>(LuaState state, nint ptr, T value) where T : class
	{
		state.PushLightUserData(ptr);
		state.PushObject(value);
		state.SetTable(LuaState.LUA_GLOBALSINDEX);
	}

	private static T? GetGlobalTablePtr<T>(LuaState state, nint ptr) where T : class
	{
		state.PushLightUserData(ptr);
		state.GetTable(LuaState.LUA_GLOBALSINDEX);
		var result = state.ToObject(-1) as T;
		state.Pop(1);
		return result;
	}

	public static Script GetScriptInstance(LuaState state)
	{
		return GetGlobalTablePtr<Script>(state, _internalScriptPtr)!;
	}

	public static LogDispatcher GetLogger(LuaState state)
	{
		return GetGlobalTablePtr<LogDispatcher>(state, _loggerPtr)!;
	}

	public void Dispose()
	{
		if (_disposed) return;
		foreach (Script script in _activeScripts.ToArray())
			Close(script);

		ReleaseActorModules();
		_disposed = true;
		GlobalLuaState.Dispose();
		if (ReferenceEquals(_defaultProvider, this))
			_defaultProvider = null;
	}

	private readonly struct MethodsCacheKey(Type type, string methodName, bool isCompatibility) : IEquatable<MethodsCacheKey>
	{
		public readonly Type Type = type;
		public readonly string MethodName = methodName;
		public readonly bool IsCompatibility = isCompatibility;

		public bool Equals(MethodsCacheKey other)
		{
			return Type == other.Type &&
			   MethodName.Equals(other.MethodName, IsCompatibility ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
				   IsCompatibility == other.IsCompatibility;
		}

		public override bool Equals(object? obj)
		{
			return obj is MethodsCacheKey other && Equals(other);
		}

		public override int GetHashCode()
		{
			StringComparer comparer = IsCompatibility ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
			return HashCode.Combine(
				Type,
				comparer.GetHashCode(MethodName),
				IsCompatibility
			);
		}
	}

	private struct PTCallbackData
	{
		public int RefID { get; set; }
		public int HandlerRefID { get; set; }
		public IntPtr FuncPtr { get; set; }
		public PTCallback Callback { get; set; }
		public LuaState State { get; set; }
	}

	private struct ThreadData
	{
		public Task<int> Task { get; set; }
		public TaskCompletionSource<int> TaskSource { get; set; }
	}

}
