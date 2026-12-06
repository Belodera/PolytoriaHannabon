// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Data;
using Polytoria.Datamodel.Services;
using Polytoria.Compatibility.Roblox;
using Polytoria.Shared;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Script = Polytoria.Datamodel.Script;

namespace Polytoria.Scripting.Luau;

public class LuaMetatable : LuaObject
{
	private static bool RequiresPersistenceUtf8(object? target, string key)
		=> target is Datastore or DatastoreService or DataStoreSetOptions or RobloxTextService or RobloxMessagingService
			|| target is Player && (key.StartsWith("Save", StringComparison.OrdinalIgnoreCase) || key.StartsWith("Load", StringComparison.OrdinalIgnoreCase));
	private const int MaxOverloadCacheEntries = 8192;
	private static readonly Dictionary<OverloadKey, (MethodInfo? methodInfo, bool hasParams)> _overloadCache = [];
	private static readonly Dictionary<MethodInfo, ParameterInfo[]> _eligibleParametersCache = [];
	private static readonly Dictionary<Type, MetamethodGroup[]> _metamethodGroupCache = [];
	private static readonly Dictionary<PropertyInfo, PropertyAccessData> _propertyAccessCache = [];
	private static readonly Dictionary<MethodInfo, MethodInvocationData> _methodInvocationCache = [];
	private static readonly Dictionary<(Type Type, string Name), bool> _exactCompatibilityMembers = [];

	private static bool DeclaresExactCompatibilityMember(
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] Type type,
		string name)
	{
		if (_exactCompatibilityMembers.TryGetValue((type, name), out bool cached)) return cached;
		PropertyInfo? property = ScriptService.GetScriptPropertyOfName(type, name, compat: true);
		bool exact = property != null && (property.GetCustomAttribute<ScriptLegacyPropertyAttribute>()?.PropertyName == name
			|| property.IsDefined(typeof(ScriptPropertyAttribute), false) && property.Name == name);
		if (!exact)
			foreach (MethodInfo method in ScriptService.ResolveMethods(type, name, compatibility: true).Methods)
			{
				ScriptMethodAttribute? regular = method.GetCustomAttribute<ScriptMethodAttribute>();
				if (method.GetCustomAttribute<ScriptLegacyMethodAttribute>()?.MethodName == name
					|| regular != null && (method.Name == name || regular.MethodName == name))
				{ exact = true; break; }
			}
		if (_exactCompatibilityMembers.Count < MaxOverloadCacheEntries) _exactCompatibilityMembers.TryAdd((type, name), exact);
		return exact;
	}

	public LuaState Lua = null!;
	[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)]
	public Type TargetType = null!;
	public LuauProvider LangProvider = null!;

	public bool HasCustomIndex = false;
	public bool HasCustomNewIndex = false;
	public bool HasToString = false;

	private async void AsyncExec(Script script, LuaState state, MethodInfo targetMethod, object? invokeResult, Exception? invokeError, TaskCompletionSource<int> tcs, CancellationToken cancellation, LuaState? runState)
	{
		// Native async methods must be invoked by the C callback itself so they
		// can install event listeners before Lua yields. Defer only completion
		// handling: a synchronously completed task must not touch the Lua stack
		// until lua_yield has returned to the VM.
		await Task.Yield();
		if (!script.ShouldContinue || !ReferenceEquals(script.LuauState, runState) || cancellation.IsCancellationRequested
			|| !state.IsCastellaValid || state.IsThreadReset()) { tcs.TrySetResult(0); return; }
		if (invokeError != null)
		{
			tcs.TrySetException(invokeError);
			return;
		}

		if (invokeResult is Task task)
		{
			try
			{
				await task.WaitAsync(cancellation);
			}
			catch (Exception ex)
			{
				tcs.TrySetException(ex);
				return;
			}

			if (!script.ShouldContinue || !ReferenceEquals(script.LuauState, runState) || cancellation.IsCancellationRequested
				|| !state.IsCastellaValid || state.IsThreadReset())
			{
				tcs.TrySetResult(0);
				return;
			}
			Type returnType = targetMethod.ReturnType;

			if (returnType == typeof(Task))
			{
				tcs.TrySetResult(0);
				return;
			}

			// --------------- HANDLE TASK ---------------
			if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
			{
				try
				{
					if (task is Task<int> intTask)
					{
						LangProvider.PushValueToLua(state, intTask.Result);
					}
					else if (task is Task<string> stringTask)
					{
						LangProvider.PushValueToLua(state, stringTask.Result);
					}
					else if (task is Task<bool> boolTask)
					{
						LangProvider.PushValueToLua(state, boolTask.Result);
					}
					else if (task is Task<object> objectTask)
					{
						LangProvider.PushValueToLua(state, objectTask.Result);
					}
					else if (task is Task<Instance> instanceTask)
					{
						LangProvider.PushValueToLua(state, instanceTask.Result);
					}
					else if (task is Task<NetworkedObject> netObjTask)
					{
						LangProvider.PushValueToLua(state, netObjTask.Result);
					}
					else if (task is Task<Clothing> clothingTask)
					{
						LangProvider.PushValueToLua(state, clothingTask.Result);
					}
					else if (task is Task<Accessory> accessoryTask)
					{
						LangProvider.PushValueToLua(state, accessoryTask.Result);
					}
					else if (task is Task<Tool> toolTask)
					{
						LangProvider.PushValueToLua(state, toolTask.Result);
					}
					else if (task is Task<HttpResponseData> responseTask)
					{
						LangProvider.PushValueToLua(state, responseTask.Result);
					}
					else if (task is Task<byte[]> byteArrayTask)
					{
						LangProvider.PushValueToLua(state, byteArrayTask.Result);
					}
					else if (task is Task<object?[]> objectArrayTask)
					{
						foreach (object? r in objectArrayTask.Result)
						{
							LangProvider.PushValueToLua(state, r);
						}
						tcs.TrySetResult(objectArrayTask.Result.Length);
						return;
					}
					else
					{
						// Script methods may legitimately return any registered IScriptObject or
						// collection type. The old closed list silently made every new Task<T>
						// incompatible even though PushValueToLua already supports its result.
						object? result = ScriptTaskResults.Read(returnType, task);
						LangProvider.PushValueToLua(state, result);
					}
					tcs.TrySetResult(1);
				}
				catch (Exception ex)
				{
					tcs.TrySetException(ex.InnerException ?? ex);
				}
			}
		}
		else
		{
			tcs.TrySetResult(0);
		}
	}

	public virtual int Index(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		Script script = LuauProvider.GetScriptInstance(state);

		object? targetObject = LangProvider.LuaToObject(state, 1, false);

		if (IsThisInvalid(targetObject))
		{
			// Destroy releases native nodes before ChildRemoved callbacks run.
			// Roblox scripts still read the removed instance's stable identity;
			// retain those managed strings without exposing disposed node state.
			if (script.Compatibility && targetObject is Instance removed && state.Type(2) == LuaType.String)
			{
				string? identityKey = state.ToString(2);
				if (identityKey == "Name" || identityKey == "ClassName")
				{
					LangProvider.PushValueToLua(state, identityKey == "Name" ? removed.Name
						: string.IsNullOrEmpty(removed.RobloxSourceClass) ? removed.ClassName : removed.RobloxSourceClass);
					return 1;
				}
			}
			state.PushNil();
			return 1;
		}

		if (targetObject is Instance instance)
		{
			LuaType t = state.Type(2);

			// Index child
			Instance? child = null;

			if (t == LuaType.String)
			{
				string? indexK = state.ToString(2);

				if (indexK != null)
				{
					if (script.Compatibility)
					{
						child = instance.LegacyFindChild(indexK);
					}
					else
					{
						child = instance.FindChild(indexK);
					}
				}
			}
			else if (t == LuaType.Number)
			{
				int indexK = (int)state.ToNumber(2) - 1;
				child = instance.FindChildByIndex(indexK);
			}

			// Exact API spelling (Character, Name, Destroy) takes precedence over
			// colliding children. Case-folded legacy aliases still yield to exact
			// authored child names such as JobName.name.Text.
			if (child != null && !(script.Compatibility && t == LuaType.String
				&& DeclaresExactCompatibilityMember(TargetType, state.ToString(2)!)))
			{
				LangProvider.PushValueToLua(state, child);
				return 1;
			}
		}

		// stack[1] = table
		// stack[2] = key
		string? key = state.ToString(2);

		if (key == null) { return 0; }

		// Call/Retrieve other script's property/functions
		if (targetObject is Script scriptref && targetObject.GetType() == script.GetType())
		{
			if (scriptref.Ran && scriptref.LuauMainThread != null && scriptref.ShouldContinue)
			{
				LuaState targetState = scriptref.LuauMainThread;
				targetState.GetGlobal(key);

				if (targetState.IsNil(-1))
				{
					targetState.Pop(1);
				}
				else
				{
					targetState.XMove(state, 1);
					return 1;
				}
			}
		}

		// Handle Object.New for NetworkedObjects
		if (key == "New")
		{
			if (TargetType.IsDefined(typeof(InstantiableAttribute)))
			{
				int newFunc(IntPtr L)
				{
					LuaState state = LuaState.FromIntPtr(L);
					NetworkedObject? parentTo = null;
					object? parentObj = LangProvider.LuaToObject(state, 1);

					if (parentObj is NetworkedObject p)
					{
						parentTo = p;
					}

					LangProvider.PushValueToLua(state, NetworkedObject.NewFromScript(script, TargetType.Name, parentTo));
					return 1;
				}

				int safeNewFunc(IntPtr L)
				{
					Exception? caughtException;

					try
					{
						return newFunc(L);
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

				state.PushCFunction(safeNewFunc, "New");

				return 1;
			}
		}

		string nativePropertyName = key;
		bool useNativeProperty = script.Compatibility && targetObject is Instance &&
			TryStripNativePropertyEscapeSuffix(key, out nativePropertyName);
		if (useNativeProperty) key = nativePropertyName;

		PropertyInfo? prop = ScriptService.GetScriptPropertyOfName(TargetType, key, script.Compatibility && !useNativeProperty);
		if (useNativeProperty && prop == null)
		{
			state.PushNil();
			return 1;
		}
		if (!useNativeProperty && script.Compatibility && targetObject is Instance compatibilityInstance &&
			RobloxPropertyRegistry.TryRead(compatibilityInstance, key, out object? compatibilityValue))
		{
			LangProvider.PushValueToLua(state, compatibilityValue);
			return 1;
		}
		ScriptService.MethodsCacheData methodInfos = ScriptService.ResolveMethods(TargetType, key, script.Compatibility);
		MethodInfo? method = methodInfos.Methods.Length == 0 ? null : methodInfos.Methods[0];

		if (!useNativeProperty && method != null)
		{
			HandlesLuaStateAttribute? handleLuaState = method.GetCustomAttribute<HandlesLuaStateAttribute>();
			if (handleLuaState != null)
			{
				return (int)method.Invoke(targetObject, [state])!;
			}
		}

		if (prop != null)
		{
			PropertyAccessData accessData = GetPropertyAccessData(prop);
			if (accessData.Permissions != ScriptPermissionFlags.None &&
				!script.PermissionFlags.HasFlag(accessData.Permissions))
			{
				throw new UnauthorizedAccessException("script does not have permission to access the specified property (" + key + ")");
			}

			if (accessData.ObsoleteMessage != null)
			{
				PT.PrintWarn($"{prop.Name} is obsolete. {accessData.ObsoleteMessage}");
			}

			object? value = script.Compatibility && !useNativeProperty
				? prop.GetValue(targetObject)
				: (accessData.Getter ?? throw new InvalidOperationException($"{prop.Name} has no generated getter"))(targetObject!);
			LangProvider.PushValueToLua(state, value);

			return 1;
		}
		else if (method != null)
		{
			int methodFunc(IntPtr L)
			{
				LuaState state = LuaState.FromIntPtr(L);

				int top = state.GetTop();
				bool persistenceArguments=RequiresPersistenceUtf8(targetObject,key);
				if (persistenceArguments)
					for (int argument = 1; argument <= top; argument++) LuauProvider.ValidatePersistenceUtf8(state, argument);
				if (methodInfos.Methods.Length == 0)
				{
					throw new InvalidOperationException("target method doesn't exist (" + key + ")");
				}

				object? firstArgument = null;
				bool skipFirstArgument = false;
				if (top > 0)
				{
					firstArgument = targetObject is RobloxActor && key.Equals("SendMessage", StringComparison.OrdinalIgnoreCase) ? LangProvider.LuaToActorMessageObject(state, 1) : persistenceArguments?LangProvider.LuaToPersistenceObject(state,1,methodInfos.ConvertParamsToGD,methodInfos.GetParamsAsFunction):LangProvider.LuaToObject(state, 1, methodInfos.ConvertParamsToGD, methodInfos.GetParamsAsFunction);
					skipFirstArgument = firstArgument == targetObject;
				}

				object?[] args = new object?[top - (skipFirstArgument ? 1 : 0)];
				int argumentIndex = 0;
				if (top > 0 && !skipFirstArgument)
					args[argumentIndex++] = firstArgument;

				for (int i = 2; i <= top; i++)
				{
					args[argumentIndex++] = targetObject is RobloxActor && key.Equals("SendMessage", StringComparison.OrdinalIgnoreCase) ? LangProvider.LuaToActorMessageObject(state, i) : persistenceArguments?LangProvider.LuaToPersistenceObject(state,i,methodInfos.ConvertParamsToGD,methodInfos.GetParamsAsFunction):LangProvider.LuaToObject(state, i, methodInfos.ConvertParamsToGD, methodInfos.GetParamsAsFunction);
				}

				return ProcessMethod(state, script, methodInfos, targetObject, key, args);
			}

			int safeMethodFunc(IntPtr L)
			{
				Exception? caughtException;

				try
				{
					return methodFunc(L);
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

			state.PushCFunction(safeMethodFunc, key, parallelCallback:
				LangProvider.ActorOwner != null && script.Compatibility ? ParallelWorldReads.Cached(targetObject, key) : null);

			return 1;
		}
		else
		{
			//GD.PushWarning(script.LuaPath, " couldn't find " + key);
			state.PushNil();
		}

		return 1;
	}

	public virtual int NewIndex(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		Script script = LuauProvider.GetScriptInstance(state);

		object? targetObject = LangProvider.LuaToObject(state, 1, false);

		if (IsThisInvalid(targetObject))
		{
			state.PushNil();
			return 1;
		}

		string? key = state.ToString(2);

		if (key == null) { return 0; }

		// Set other script's globals
		if (targetObject is Script scriptref && targetObject.GetType() == script.GetType())
		{
			if (scriptref.Ran && scriptref.LuauMainThread != null && scriptref.ShouldContinue)
			{
				LuaState targetState = scriptref.LuauMainThread;

				state.PushValue(3);
				state.XMove(targetState, 1);
				targetState.SetGlobal(key);
				return 0;
			}
		}

		string nativePropertyName = key;
		bool useNativeProperty = script.Compatibility && targetObject is Instance &&
			TryStripNativePropertyEscapeSuffix(key, out nativePropertyName);
		if (useNativeProperty) key = nativePropertyName;

		if (!useNativeProperty && script.Compatibility && targetObject is Instance compatibilityInstance)
		{
			if (compatibilityInstance is StringValue stringValue && key == "Value" && state.Type(3) == LuaType.String)
			{
				byte[] bytes = state.ToStringBytes(3)!;
				try { stringValue.Value = RobloxBinaryString.StrictUtf8.GetString(bytes); }
				catch (System.Text.DecoderFallbackException) { stringValue.SetRobloxBinaryValue(bytes); }
				return 0;
			}
			object? compatibilityValue = LangProvider.LuaToObject(state, 3, getAsFunction: true);
			if (RobloxPropertyRegistry.TryWrite(compatibilityInstance, key, compatibilityValue)) return 0;
		}

		PropertyInfo? prop = ScriptService.GetScriptPropertyOfName(TargetType, key, script.Compatibility && !useNativeProperty);
		if (useNativeProperty && prop == null)
			throw new InvalidOperationException($"Polytoria property '{key}' does not exist on {TargetType.Name}.");
        if (prop != null && prop.GetSetMethod() == null)
			throw new InvalidOperationException($"Property '{key}' on {TargetType.Name} is read-only.");

		if (prop != null && prop.CanWrite)
		{
			MethodInfo? setter = prop.GetSetMethod();

			if (setter != null)
			{
				// Read value
				object? propSetTo = LangProvider.LuaToObject(state, 3, getAsFunction: true);
				object? convertedValue = ScriptService.ConvertToPropertyType(propSetTo, prop.PropertyType);

				if (convertedValue == null && !IsNullableType(prop.PropertyType))
				{
					throw new Exception("member " + prop.Name + " cannot be assigned to nil.");
				}

				if (script.Compatibility && !useNativeProperty)
				{
					prop.SetValue(targetObject, convertedValue);
				}
				else
				{
					PropertyAccessData accessData = GetPropertyAccessData(prop);
					if (accessData.Setter == null)
					{
						throw new Exception("member " + prop.Name + " cannot be assigned to.");
					}
					accessData.Setter(targetObject!, convertedValue);
				}
				return 0;
			}
			else
			{
				throw new Exception("member " + prop.Name + " cannot be assigned to.");
			}
		}
		else
		{
			if (!script.Compatibility)
			{
				throw new Exception("member " + key + " doesn't exist");
			}
			else
			{
				GD.PushWarning("member " + key + " doesn't exist");
			}
			return 0;
		}
	}

	private static bool TryStripNativePropertyEscapeSuffix(string key, out string nativePropertyName)
	{
		string suffix = RobloxPropertyRegistry.NativePropertyEscapeSuffix;
		if (key.Length > suffix.Length && key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
		{
			nativePropertyName = key[..^suffix.Length];
			return nativePropertyName.Length > 0;
		}

		nativePropertyName = key;
		return false;
	}

	public virtual int NameCall(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);
		Script script = LuauProvider.GetScriptInstance(state);

		string? key = state.GetNameCallAtom();
		bool isFallback = string.IsNullOrEmpty(key);

		if (isFallback)
		{
			// Fallback for edge cases where __namecall is invoked manually
			key = state.ToString(2);
		}

		if (key == null) { throw new InvalidOperationException($"namecall key is null"); }

		object? targetObject = LangProvider.LuaToObject(state, 1, false);

		if (IsThisInvalid(targetObject))
		{
			state.PushNil();
			return 1;
		}

		ScriptService.MethodsCacheData methodInfos = ScriptService.ResolveMethods(TargetType, key, script.Compatibility);

		if (methodInfos.Methods.Length == 0)
		{
			throw new InvalidOperationException($"target method doesn't exist ({key})");
		}

		// Process arguments
		int top = state.GetTop();
		int firstArgument = isFallback ? 3 : 2;
		bool persistenceArguments=RequiresPersistenceUtf8(targetObject,key);
		if (persistenceArguments)
			for (int argument = firstArgument; argument <= top; argument++) LuauProvider.ValidatePersistenceUtf8(state, argument);

		int argumentCount = Math.Max(0, top - firstArgument + 1) + (methodInfos.SemiStatic ? 1 : 0);
		object?[] args = new object?[argumentCount];
		int argumentIndex = 0;

		// Push self if function is semi-static.
		if (methodInfos.SemiStatic)
		{
			args[argumentIndex++] = LangProvider.LuaToObject(state, 1, methodInfos.ConvertParamsToGD, methodInfos.GetParamsAsFunction);
		}

		for (int i = firstArgument; i <= top; i++)
		{
			args[argumentIndex++] = targetObject is RobloxActor && key.Equals("SendMessage", StringComparison.OrdinalIgnoreCase) ? LangProvider.LuaToActorMessageObject(state, i) : persistenceArguments?LangProvider.LuaToPersistenceObject(state,i,methodInfos.ConvertParamsToGD,methodInfos.GetParamsAsFunction):LangProvider.LuaToObject(state, i, methodInfos.ConvertParamsToGD, methodInfos.GetParamsAsFunction);
		}

		return ProcessMethod(state, script, methodInfos, targetObject, key, args);
	}

	public int IndexWrapper(IntPtr L)
	{
		Exception? caughtException;
		try
		{
			return Index(L);
		}
		catch (Exception ex)
		{
			caughtException = ex;
		}

		if (caughtException != null)
		{
			LuaState state = LuaState.FromIntPtr(L);
			if (Globals.IsBetaBuild)
			{
				return state.Error(caughtException.InnerException?.ToString() ?? caughtException.ToString());
			}
			else
			{
				return state.Error(caughtException.InnerException?.Message ?? caughtException.Message);
			}
		}

		return 0;
	}

	public int NewIndexWrapper(IntPtr L)
	{
		Exception? caughtException;
		try
		{
			return NewIndex(L);
		}
		catch (Exception ex)
		{
			caughtException = ex;
		}

		if (caughtException != null)
		{
			LuaState state = LuaState.FromIntPtr(L);
			if (Globals.IsBetaBuild)
			{
				return state.Error(caughtException.InnerException?.ToString() ?? caughtException.ToString());
			}
			else
			{
				return state.Error(caughtException.InnerException?.Message ?? caughtException.Message);
			}
		}

		return 0;
	}

	public int NameCallWrapper(IntPtr L)
	{
		Exception? caughtException;
		try
		{
			return NameCall(L);
		}
		catch (Exception ex)
		{
			caughtException = ex;
		}

		if (caughtException != null)
		{
			LuaState state = LuaState.FromIntPtr(L);
			if (Globals.IsBetaBuild)
			{
				return state.Error(caughtException.InnerException?.ToString() ?? caughtException.ToString());
			}
			else
			{
				return state.Error(caughtException.InnerException?.Message ?? caughtException.Message);
			}
		}

		return 0;
	}

	public virtual void RegisterMetamethods()
	{
		foreach (MetamethodGroup group in GetMetamethodGroups(TargetType))
		{
			ScriptMetamethodAttribute attr = group.Attribute;
			MethodInfo[] methods = group.Methods;
			HandlesLuaStateAttribute? handleLuaState = group.HandleLuaState;

			string indexer = attr.Metamethod switch
			{
				ScriptObjectMetamethod.Add => "__add",
				ScriptObjectMetamethod.Sub => "__sub",
				ScriptObjectMetamethod.Call => "__call",
				ScriptObjectMetamethod.Concat => "__concat",
				ScriptObjectMetamethod.Div => "__div",
				ScriptObjectMetamethod.Eq => "__eq",
				ScriptObjectMetamethod.Iter => "__iter",
				ScriptObjectMetamethod.Le => "__le",
				ScriptObjectMetamethod.Len => "__len",
				ScriptObjectMetamethod.Lt => "__lt",
				ScriptObjectMetamethod.Mod => "__mod",
				ScriptObjectMetamethod.Mul => "__mul",
				ScriptObjectMetamethod.Pow => "__pow",
				ScriptObjectMetamethod.ToString => "__tostring",
				ScriptObjectMetamethod.Unm => "__unm",
				ScriptObjectMetamethod.Index => "__index",
				ScriptObjectMetamethod.NewIndex => "__newindex",
				_ => ""
			};

			// Allow nil in argument on some metamethods
			// Some callers incorrectly pass nil to metamethods, unsupporting metamethods will have nil stripped from their argument list.
			bool allowNilInArg = attr.Metamethod is
				ScriptObjectMetamethod.Call or
				ScriptObjectMetamethod.Index or
				ScriptObjectMetamethod.NewIndex or
				ScriptObjectMetamethod.Iter;

			if (attr.Metamethod == ScriptObjectMetamethod.Index)
			{
				HasCustomIndex = true;
			}
			else if (attr.Metamethod == ScriptObjectMetamethod.NewIndex)
			{
				HasCustomNewIndex = true;
			}
			else if (attr.Metamethod == ScriptObjectMetamethod.ToString)
			{
				HasToString = true;
			}

			// Metamethod implementation
			int metamethodFunc(IntPtr L)
			{
				LuaState state = LuaState.FromIntPtr(L);

				object? targetObject = LangProvider.LuaToObject(state, 1, false);

				if (handleLuaState != null)
				{
					return (int)methods[0].Invoke(targetObject, [state])!;
				}

				int additional = 0;

				if (attr.Metamethod == ScriptObjectMetamethod.Index || attr.Metamethod == ScriptObjectMetamethod.NewIndex)
				{
					additional = 1;
				}

				int argsCount = state.GetTop() - additional;

				object? val;

				// Ignore for equals in-case of deletion
				if (IsThisInvalid(targetObject) && attr.Metamethod != ScriptObjectMetamethod.Eq)
				{
					state.PushNil();
					return 1;
				}

				List<object?> argList = [];
				for (int i = 0; i < argsCount; i++)
				{
					var v = LangProvider.LuaToObject(state, i + 1 + additional, attr.ConvertParamsToGD);
					if (v != null || allowNilInArg)
						argList.Add(v);
				}

				object?[] args = [.. argList];

				MethodInfo m = ResolveOverload(methods, args, out bool hasParams) ?? throw new Exception("couldn't find metamethod with matching overload");

				try
				{
					val = m.Invoke(targetObject, args);

					// Handle __iter: push an iterator function, nil, nil
					if (attr.Metamethod is ScriptObjectMetamethod.Iter)
					{
						if (val is not IEnumerable enumerable)
						{
							state.PushNil();
							return 1;
						}

						IEnumerator enumerator = enumerable.GetEnumerator();

						int iteratorFunc(IntPtr iterL)
						{
							LuaState iterState = LuaState.FromIntPtr(iterL);

							if (!enumerator.MoveNext())
							{
								// Signal iteration end
								iterState.PushNil();
								return 1;
							}

							object current = enumerator.Current;

							// Unpack the tuple
							if (current is ITuple tuple && tuple.Length == 2)
							{
								LangProvider.PushValueToLua(iterState, tuple[0]);
								LangProvider.PushValueToLua(iterState, tuple[1]);
								return 2;
							}

							// Fallback: push the whole value
							LangProvider.PushValueToLua(iterState, current);
							return 1;
						}

						int safeIteratorFunc(IntPtr L)
						{
							Exception? caughtException;

							try
							{
								return iteratorFunc(L);
							}
							catch (Exception ex)
							{
								caughtException = ex;
							}

							if (caughtException != null)
							{
								LuaState state = LuaState.FromIntPtr(L);
								return state.Error(TargetType.Name + " metamethod error " + indexer + ": " + (caughtException.InnerException?.Message ?? caughtException.Message));
							}

							return 0;
						}

						// Push: iterator function, nil (state), nil (initial control value)
						// This type metatable is cached across coroutines. Return the
						// closure on the calling stack, not its original creating stack.
						state.PushCFunction(safeIteratorFunc, indexer + "_iter");
						state.PushNil();
						state.PushNil();
						return 3;
					}

					LangProvider.PushValueToLua(state, val);
					return 1;
				}
				catch (Exception ex)
				{
					PT.PrintErrV(ex.Message, " argn: ", args.Length);
					foreach (var item in args)
					{
						PT.PrintErrV(item, $" ({item?.GetType()})");
					}
					throw;
				}
			}

			int safeMetaMethodFunc(IntPtr L)
			{
				Exception? caughtException;

				try
				{
					return metamethodFunc(L);
				}
				catch (Exception ex)
				{
					caughtException = ex;
				}

				if (caughtException != null)
				{
					LuaState state = LuaState.FromIntPtr(L);
					return state.Error(TargetType.Name + " metamethod error " + indexer + ": " + (caughtException.InnerException?.Message ?? caughtException.Message));
				}

				return 0;
			}

			Lua.PushCFunction(safeMetaMethodFunc, indexer);

			Lua.SetField(-2, indexer);
		}
	}

	private static MetamethodGroup[] GetMetamethodGroups(Type type)
	{
		if (_metamethodGroupCache.TryGetValue(type, out MetamethodGroup[]? cached)) return cached;
		var byMetamethod = new Dictionary<ScriptObjectMetamethod, List<(MethodInfo Method, ScriptMetamethodAttribute Attribute)>>();
		var order = new List<ScriptObjectMetamethod>();
		foreach (var item in ScriptService.GetMetamethods(type))
		{
			if (!byMetamethod.TryGetValue(item.Attribute.Metamethod, out var methods))
			{
				methods = new List<(MethodInfo, ScriptMetamethodAttribute)>();
				byMetamethod.Add(item.Attribute.Metamethod, methods);
				order.Add(item.Attribute.Metamethod);
			}
			methods.Add(item);
		}
		MetamethodGroup[] groups = new MetamethodGroup[order.Count];
		for (int i = 0; i < order.Count; i++)
		{
			var methods = byMetamethod[order[i]];
			MethodInfo[] methodArray = new MethodInfo[methods.Count];
			for (int j = 0; j < methods.Count; j++) methodArray[j] = methods[j].Method;
			groups[i] = new MetamethodGroup(methods[0].Attribute, methodArray,
				methodArray[0].GetCustomAttribute<HandlesLuaStateAttribute>());
		}
		_metamethodGroupCache.Add(type, groups);
		return groups;
	}

	public int ToString(IntPtr L)
	{
		LuaState state = LuaState.FromIntPtr(L);

		object? targetObject = LangProvider.LuaToObject(state, 1, false);

		if (targetObject != null)
		{
			state.PushString("<" + targetObject.GetType().Name + ">");
		}
		else
		{
			state.PushString("<null>");
		}

		return 1;
	}

	private static bool IsThisInvalid(object? targetObject)
	{
		if (targetObject is NetworkedObject netObj && netObj.IsDeleted)
		{
			return true;
		}
		return false;
	}

	private int ProcessMethod(LuaState state, Script script, ScriptService.MethodsCacheData methodInfos, object? targetObject, string key, object?[] args)
	{
		int argsCount = args.Length;

		MethodInfo? targetMethod = ResolveOverload(methodInfos.Methods, args, out bool hasParams);

		if (targetMethod == null)
		{
			if (!script.Compatibility)
			{
				throw new InvalidOperationException("couldn't find method with matching overload (" + key + ")");
			}
			else
			{
				PT.PrintErr(script.LuaPath, " couldn't find method with matching overload (" + key + ")");
			}
			return 0;
		}

		bool methodIsStatic = targetMethod.IsStatic;

		if (targetObject == null && !methodIsStatic)
		{
			throw new Exception("attempt to call non static method on a static object (" + key + ")");
		}

		MethodInvocationData invocationData = GetMethodInvocationData(targetMethod);
		if (invocationData.Permissions != ScriptPermissionFlags.None &&
			!script.PermissionFlags.HasFlag(invocationData.Permissions))
		{
			throw new UnauthorizedAccessException("script does not have permission to call the specified method (" + targetMethod.Name + ")");
		}

		if (invocationData.ObsoleteMessage != null)
		{
			PT.PrintWarn($"{targetMethod.Name} is obsolete. {invocationData.ObsoleteMessage}");
		}

		// Prepare args array formatted for params
		ParameterInfo[] parametersFinal = invocationData.Parameters;
		int callerParamIndex = invocationData.CallerParamIndex;

		object?[] invokeArgs = new object?[parametersFinal.Length];

		if (hasParams)
		{
			int fixedParamCount = parametersFinal.Length - 1;
			int paramsCount = Math.Max(0, argsCount - fixedParamCount);
			Type paramsElementType = parametersFinal[^1].ParameterType.GetElementType()!;

			// Convert fixed args
			for (int i = 0; i < fixedParamCount; i++)
				invokeArgs[i] = ScriptService.ConvertToPropertyType(args[i], parametersFinal[i].ParameterType);

			// Convert params args
			Array paramsArray = Array.CreateInstance(paramsElementType, paramsCount);
			for (int i = 0; i < paramsCount; i++)
				paramsArray.SetValue(ScriptService.ConvertToPropertyType(args[fixedParamCount + i], paramsElementType), i);

			invokeArgs[^1] = paramsArray;
		}
		else
		{
			// No params, just convert arguments
			int argIndex = 0;
			for (int i = 0; i < parametersFinal.Length; i++)
			{
				if (i == callerParamIndex)
					continue; // Skip the caller parameter

				if (argIndex < argsCount)
				{
					invokeArgs[i] = ScriptService.ConvertToPropertyType(args[argIndex], parametersFinal[i].ParameterType);
					argIndex++;
				}
				else
				{
					invokeArgs[i] = parametersFinal[i].HasDefaultValue ? parametersFinal[i].DefaultValue : null;
				}
			}
		}

		// Apply caller if ScriptingCallerAttribute is found
		if (callerParamIndex >= 0)
			invokeArgs[callerParamIndex] = script;

		if (invocationData.IsAsync)
		{
			if (script.Compatibility && targetObject is Instance parent
				&& targetMethod.DeclaringType == typeof(Instance)
				&& targetMethod.Name == nameof(Instance.RobloxWaitForChild))
			{
				// An already-present child must return in this Lua turn. Yielding a
				// completed Task lets destruction/respawn run before the next member
				// read (for example Humanoid.Died), which then sees a deleted proxy.
				CancellationToken readyCancellation = LuauProvider.TaskCancellation(state, script);
				using var readyHostCall = LuauProvider.EnterHostCall(script, readyCancellation);
				if (parent.TryGetExistingRobloxWaitChild((string)invokeArgs[0]!, (double?)invokeArgs[1], out Instance? readyChild))
				{
					LangProvider.PushValueToLua(state, readyChild);
					return 1;
				}
			}
			// Reject a forbidden yield before invoking a native async method: its
			// body may install listeners or mutate state before its first await.
			LuauProvider.CheckCanYield(state);
			if (!state.IsYieldable())
				throw new InvalidOperationException("Cannot yield across a metamethod/C-call boundary.");
			TaskCompletionSource<int> tcs = new();
			LuauProvider.SetYieldTask(state, tcs.Task);
			// Native work may synchronously invoke callbacks before returning its
			// Task. Bind completion to the caller before those callbacks run.
			CancellationToken cancellation = LuauProvider.TaskCancellation(state, script);
			LuaState? runState = script.LuauState;
			object? invokeResult = null;
			Exception? invokeError = null;
			try
			{
				using var hostCall = LuauProvider.EnterHostCall(script, cancellation);
				invokeResult = (script.Compatibility
					? targetMethod.Invoke(targetObject, invokeArgs)
					: (invocationData.Invoker ?? throw new InvalidOperationException($"{targetMethod.Name} has no generated invoker"))(targetObject, invokeArgs))!;
			}
			catch (Exception ex)
			{
				invokeError = ex.InnerException ?? ex;
			}
			AsyncExec(script, state, targetMethod, invokeResult, invokeError, tcs, cancellation, runState);
			return state.Yield(1);
		}
		else
		{
			object? result = script.Compatibility
				? targetMethod.Invoke(targetObject, invokeArgs)
				: (invocationData.Invoker ?? throw new InvalidOperationException($"{targetMethod.Name} has no generated invoker"))(targetObject, invokeArgs);
			// Roblox methods such as CFrame:GetComponents and ToEulerAnglesXYZ
			// return multiple Lua values. Compatibility methods express those as an
			// object array; do not collapse it into one userdata value.
			// CLR arrays are covariant: Player[], Instance[], and string[] all
			// satisfy `result is object[]`. Only methods declaring object[] are
			// explicit multi-return compatibility methods; ordinary arrays must
			// be pushed as one Lua table, including an empty GetPlayers() result.
			if (script.Compatibility && targetMethod.ReturnType == typeof(object[]) && result is object?[] multiple)
			{
				foreach (object? item in multiple) LangProvider.PushValueToLua(state, item);
				return multiple.Length;
			}
			LangProvider.PushValueToLua(state, result);
			return 1;
		}
	}

	private static PropertyAccessData GetPropertyAccessData(PropertyInfo property)
	{
		if (_propertyAccessCache.TryGetValue(property, out PropertyAccessData cached))
			return cached;

		ScriptPropertyAttribute? scriptAttribute = property.GetCustomAttribute<ScriptPropertyAttribute>();
		Attributes.ObsoleteAttribute? obsoleteAttribute = property.GetCustomAttribute<Attributes.ObsoleteAttribute>();
		PropertyAccessData result = new(
			scriptAttribute?.Permissions ?? ScriptPermissionFlags.None,
			obsoleteAttribute?.Message,
			ScriptInterfaceInvokers.TryGetGetter(property),
			ScriptInterfaceInvokers.TryGetSetter(property));
		_propertyAccessCache[property] = result;
		return result;
	}

	private static MethodInvocationData GetMethodInvocationData(MethodInfo method)
	{
		if (_methodInvocationCache.TryGetValue(method, out MethodInvocationData cached))
			return cached;

		ParameterInfo[] parameters = method.GetParameters();
		ScriptMethodAttribute? scriptAttribute = method.GetCustomAttribute<ScriptMethodAttribute>();
		Attributes.ObsoleteAttribute? obsoleteAttribute = method.GetCustomAttribute<Attributes.ObsoleteAttribute>();
		MethodInvocationData result = new(
			parameters,
			Array.FindIndex(parameters, p => p.IsDefined(typeof(ScriptingCallerAttribute))),
			scriptAttribute?.Permissions ?? ScriptPermissionFlags.None,
			obsoleteAttribute?.Message,
			ScriptService.IsAsyncMethod(method),
			ScriptInterfaceInvokers.TryGetInvoker(method));
		_methodInvocationCache[method] = result;
		return result;
	}

	private static bool IsNullableType(Type type)
	{
		// Reference types are always nullable
		if (!type.IsValueType) return true;

		// Check for Nullable<T> (e.g. int?, float?)
		return Nullable.GetUnderlyingType(type) != null;
	}

	private static MethodInfo? ResolveOverload(MethodInfo[] methods, object?[] args, out bool hasParams)
	{
		hasParams = false;
		if (methods.Length == 0) return null;

		bool cacheable = IsOverloadShapeStable(args);
		OverloadKey key = default;
		if (cacheable)
		{
			key = new OverloadKey(methods[0].DeclaringType!, methods[0].Name, args);
			if (_overloadCache.TryGetValue(key, out var cached))
			{
				hasParams = cached.hasParams;
				return cached.methodInfo;
			}
		}

		MethodInfo? result = ResolveOverloadUncached(methods, args, out hasParams);
		// Argument type combinations come from script values and can vary
		// indefinitely in a long-running server. Keep the cache bounded; once full,
		// uncached shapes still resolve correctly without retaining more keys.
		if (cacheable && _overloadCache.Count < MaxOverloadCacheEntries)
			_overloadCache[key] = (result, hasParams);
		return result;
	}

	private static bool IsOverloadShapeStable(object?[] args)
	{
		for (int i = 0; i < args.Length; i++)
		{
			object? arg = args[i];
			if (arg is string or double or Array or System.Collections.IDictionary or RobloxEnumItem or IScriptGDObject)
				return false;
		}
		return true;
	}

	private static MethodInfo? ResolveOverloadUncached(MethodInfo[] methods, object?[] args, out bool hasParams)
	{
		hasParams = false;

		foreach (var m in methods)
		{
			ParameterInfo[] eligible = GetEligibleParameters(m);

			bool isParams = eligible.Length > 0 && Attribute.IsDefined(eligible[^1], typeof(ParamArrayAttribute));
			int fixedCount = isParams ? eligible.Length - 1 : eligible.Length;

			// Arity checks
			if (!isParams && args.Length > eligible.Length) continue;
			if (isParams && args.Length < fixedCount) continue;

			// Type compatibility
			bool compatible = true;

			// All fixed params beyond args must have defaults
			for (int i = args.Length; i < fixedCount; i++)
			{
				if (!eligible[i].HasDefaultValue)
				{
					// Allow missing args if the param accepts null
					Type pt = eligible[i].ParameterType;
					bool acceptsNull = !pt.IsValueType || Nullable.GetUnderlyingType(pt) != null;
					if (!acceptsNull) { compatible = false; break; }
				}
			}

			for (int i = 0; i < args.Length; i++)
			{
				Type paramType = (isParams && i >= fixedCount)
					? eligible[^1].ParameterType.GetElementType()!
					: eligible[i].ParameterType;

				object? arg = args[i];
				if (arg is null)
				{
					if (!paramType.IsClass && Nullable.GetUnderlyingType(paramType) == null)
					{ compatible = false; break; }
				}
				else
				{
					if (!paramType.IsAssignableFrom(arg.GetType()) &&
						!ScriptService.IsObjectConvertible(arg, paramType))
					{ compatible = false; break; }
				}
			}

			if (!compatible) continue;

			hasParams = isParams;
			return m;
		}

		return null;
	}

	private static ParameterInfo[] GetEligibleParameters(MethodInfo method)
	{
		if (_eligibleParametersCache.TryGetValue(method, out ParameterInfo[]? cached)) return cached;
		ParameterInfo[] parameters = method.GetParameters();
		int eligibleCount = 0;
		for (int i = 0; i < parameters.Length; i++)
			if (!parameters[i].IsDefined(typeof(ScriptingCallerAttribute))) eligibleCount++;

		ParameterInfo[] eligible;
		if (eligibleCount == parameters.Length)
		{
			eligible = parameters;
		}
		else
		{
			eligible = new ParameterInfo[eligibleCount];
			for (int i = 0, j = 0; i < parameters.Length; i++)
				if (!parameters[i].IsDefined(typeof(ScriptingCallerAttribute))) eligible[j++] = parameters[i];
		}
		_eligibleParametersCache.Add(method, eligible);
		return eligible;
	}

	private readonly struct OverloadKey : IEquatable<OverloadKey>
	{
		private readonly Type _declaringType;
		private readonly string _methodName;
		private readonly int _argCount;
		private readonly Type? _arg0;
		private readonly Type? _arg1;
		private readonly Type? _arg2;
		private readonly Type? _arg3;
		private readonly Type?[]? _extraArgTypes;
		private readonly int _hashCode;

		public OverloadKey(Type declaringType, string methodName, object?[] args)
		{
			_declaringType = declaringType;
			_methodName = methodName;
			_argCount = args.Length;
			_arg0 = args.Length > 0 ? args[0]?.GetType() : null;
			_arg1 = args.Length > 1 ? args[1]?.GetType() : null;
			_arg2 = args.Length > 2 ? args[2]?.GetType() : null;
			_arg3 = args.Length > 3 ? args[3]?.GetType() : null;
			_extraArgTypes = args.Length > 4 ? new Type?[args.Length - 4] : null;

			HashCode h = new();
			h.Add(declaringType);
			h.Add(methodName);

			for (int i = 0; i < args.Length; i++)
			{
				Type? t = args[i]?.GetType();
				if (i >= 4) _extraArgTypes![i - 4] = t;
				h.Add(t);
			}

			_hashCode = h.ToHashCode();
		}

		public bool Equals(OverloadKey other)
		{
			if (_declaringType != other._declaringType) return false;
			if (_methodName != other._methodName) return false;
			if (_argCount != other._argCount) return false;

			if (_arg0 != other._arg0 || _arg1 != other._arg1 || _arg2 != other._arg2 || _arg3 != other._arg3)
				return false;
			for (int i = 4; i < _argCount; i++)
				if (_extraArgTypes![i - 4] != other._extraArgTypes![i - 4]) return false;

			return true;
		}

		public override bool Equals(object? obj) => obj is OverloadKey k && Equals(k);
		public override int GetHashCode() => _hashCode;
	}

	private readonly record struct MetamethodGroup(
		ScriptMetamethodAttribute Attribute,
		MethodInfo[] Methods,
		HandlesLuaStateAttribute? HandleLuaState);

	private readonly record struct PropertyAccessData(
		ScriptPermissionFlags Permissions,
		string? ObsoleteMessage,
		Func<object, object?>? Getter,
		Action<object, object?>? Setter);

	private readonly record struct MethodInvocationData(
		ParameterInfo[] Parameters,
		int CallerParamIndex,
		ScriptPermissionFlags Permissions,
		string? ObsoleteMessage,
		bool IsAsync,
		Func<object?, object?[], object?>? Invoker);
}
