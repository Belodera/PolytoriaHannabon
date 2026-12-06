// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
#if CREATOR
using Polytoria.Datamodel.Creator;
#endif
using Polytoria.Datamodel.Data;
using Polytoria.Scripting;
using Polytoria.Scripting.Datatypes;
using Polytoria.Scripting.Luau;
using Polytoria.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Polytoria.Datamodel.Services;

[Static("ScriptService")]
public sealed partial class ScriptService : Instance
{
	[ScriptLegacyProperty("Error")]
	public PTSignal<string, string, Script> RobloxError { get; private set; } = new();
	[SaveInclude, ScriptLegacyProperty("LoadStringEnabled")] public bool RobloxLoadStringEnabled { get; set; }
	[ScriptLegacyProperty("AutoRuns")] public bool RobloxTestAutoRuns { get; set; }
	[ScriptLegacyProperty("Description")] public string RobloxTestDescription { get; set; } = "";
	[ScriptLegacyProperty("Is30FpsThrottleEnabled")] public bool RobloxTestIs30FpsThrottleEnabled { get; set; }
	[ScriptLegacyProperty("IsPhysicsEnvironmentalThrottled")] public bool RobloxTestIsPhysicsEnvironmentalThrottled { get; set; }
	[ScriptLegacyProperty("IsSleepAllowed")] public bool RobloxTestIsSleepAllowed { get; set; } = true;
	[ScriptLegacyProperty("NumberOfPlayers")] public int RobloxTestNumberOfPlayers { get; set; }
	[ScriptLegacyProperty("Timeout")] public double RobloxTestTimeout { get; set; } = 10;
	private const DynamicallyAccessedMemberTypes DynamicallyAccessedTypes = DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods;
	// Script-supplied member names can be arbitrary. Keep reflection caches
	// bounded so unique lookups cannot grow process memory without limit.
	private const int MaxReflectionCacheEntries = 16_384;

	private static readonly Dictionary<CacheKey, MethodsCacheData> _methodsCache = [];
	private static readonly Dictionary<CacheKey, PropertyInfo?> _propertyCache = [];
	private static readonly Dictionary<Type, (MethodInfo, ScriptMetamethodAttribute)[]> _metaMethodCache = [];
	private static readonly ConcurrentDictionary<Type, Type[]> _genericArgumentsCache = new();
	private static readonly ConcurrentDictionary<Type, PropertyInfo[]> _publicPropertiesCache = new();
	private static readonly ConcurrentDictionary<Type, MethodInfo[]> _publicMethodsCache = new();

	// Dictionary of all proxies
	public static readonly Dictionary<Type, Type> ProxyMap = new()
	{
		{ typeof(Vector3), typeof(PTVector3) },
		{ typeof(Vector2), typeof(PTVector2) },
		{ typeof(Color), typeof(PTColor) },
		{ typeof(Quaternion), typeof(PTQuaternion) },
		{ typeof(Aabb), typeof(PTBounds) },
		{ typeof(Variant), typeof(PTVariant) },
	};

	// Dictionary of all data type exposed to scripting
	public static readonly Dictionary<string, Type> GlobalDataMap = new()
	{
		{ "Vector3", typeof(PTVector3) },
		{ "Vector2", typeof(PTVector2) },
		{ "Quaternion", typeof(PTQuaternion) },
		{ "Color", typeof(PTColor) },
		{ "Variant", typeof(PTVariant) },
		{ "Bounds", typeof(PTBounds) },
		{ "NetMessage", typeof(NetMessage) },
		{ "HttpRequestData", typeof(HttpRequestData) },
		{ "HttpResponseData", typeof(HttpResponseData) },
		{ "NewServerRequestData", typeof(NewServerRequestData) },
		{ "InputButton", typeof(InputButton) },
		{ "ColorSeries", typeof(ColorSeries) },
		{ "NumberSeries", typeof(NumberSeries) },
		{ "NumberRange", typeof(NumberRange) },
		{ "UIScale", typeof(UIScale) },
		{ "ShadowLayer", typeof(ShadowLayer) },
	};

	// Dictionary of all enum exposed to scripting (populated by source generator)
	public static readonly Dictionary<string, Type> EnumMap = new(ScriptEnumMapInitializer.EnumMap);

	private readonly Dictionary<ScriptLanguagesEnum, IScriptLanguageProvider> _languageProviders = [];
    private readonly HashSet<RobloxActor> _parallelActors = [];
    internal bool ClosingParallelActors { get; private set; }
    internal void OwnParallelActor(RobloxActor actor) => _parallelActors.Add(actor);
    internal void ReleaseParallelActor(RobloxActor actor) => _parallelActors.Remove(actor);

	public LogDispatcher Logger { get; private set; } = null!;

	public ScriptService()
	{
		if (Globals.UseNodes)
		{
			// Only allow node creation here, scripting will be disabled in non node env (eg. unit tests)
			RegisterLanguageProvider(ScriptLanguagesEnum.Luau, new LuauProvider());
		}
	}

	public override void Init()
	{
		Logger = new()
		{
			Name = "LogDispatch",
			Root = Root
		};
		Logger.InitEntry();
		Logger.SetNetworkParent(this);
		base.Init();
	}

	public override void PreDelete()
	{
        ClosingParallelActors = true;
        foreach (var actor in _parallelActors.ToArray()) actor.CloseParallelRuntime();
        _parallelActors.Clear();
		foreach (var provider in _languageProviders.Values)
		{
			provider.Dispose();
		}
		base.PreDelete();
	}

	public void Run(Script script)
	{
		PT.Print("Running script: ", script.LuaPath);

        IScriptLanguageProvider? provider;
        if (script.ChosenLanguage == ScriptLanguagesEnum.Luau && script is ServerScript
            && script.Root.Network.IsServer && script.GetActor() is { } actor)
            provider = actor.GetProvider();
        else if (!_languageProviders.TryGetValue(script.ChosenLanguage, out provider))
		{
			throw new Exception(script.ChosenLanguage + " is not provided");
		}

		script.LanguageProvider = provider;
		provider.Run(script);
	}

	public void CompileScript(Script script)
	{
		Script.InvalidateLegacyAuthoredAssets();
        IScriptLanguageProvider? provider = script.LanguageProvider;
        if (provider == null && !_languageProviders.TryGetValue(script.ChosenLanguage, out provider))
		{
			throw new Exception(script.ChosenLanguage + " is not provided");
		}

		if (string.IsNullOrWhiteSpace(script.Source)) return;

		script.Bytecode = provider.CompileSource(script.Source);
	}

	public static void Close(Script script)
	{
		PT.Print("Closing script: ", script.LuaPath);

		script.LanguageProvider.Close(script);
	}

	private void RegisterLanguageProvider(ScriptLanguagesEnum lang, IScriptLanguageProvider provider)
	{
		_languageProviders.Add(lang, provider);
	}

	public static Dictionary<string, IScriptObject?> GetStaticObjects(World root, Script? script = null)
	{
		Dictionary<string, IScriptObject?> dir = new()
		{
			{ "Environment", root.Environment },
			{ "Lighting", root.Lighting },
			{ "Players", root.Players },
			{ "ScriptService", root.ScriptService },
			{ "Hidden", root.Hidden },
			{ "ServerHidden", root.ServerHidden },
			{ "PlayerDefaults", root.PlayerDefaults },
			{ "PlayerGUI", root.PlayerGUI },
			{ "Chat", root.Chat },
			{ "Filter", root.Filter },
			{ "Camera", root.Environment.CurrentCamera },
			{ "Assets", root.Assets },
			{ "Input", root.Input },
			{ "Achievements", root.Achievements },
			{ "Tween", root.Tween },
			{ "CoreUI", root.CoreUI },
			{ "Stats", root.Stats },
			{ "Teams", root.Teams },
			{ "Datastore", root.Datastore },
			{ "Http", root.Http },
			{ "Insert", root.Insert },
			{ "Purchases", root.Purchases },
			{ "Capture", root.Capture },
			{ "Presence", root.Presence },
			{ "Preferences", root.Preferences },
			{ "Worlds", root.Worlds },
			{ "Hooks", root.Hooks }
		};

		if (script != null)
		{
#if CREATOR
			if (script.PermissionFlags.HasFlag(ScriptPermissionFlags.CreatorAccess))
			{
				dir.Add("Creator", CreatorService.Singleton);
			}
#endif
			if (script.PermissionFlags.HasFlag(ScriptPermissionFlags.IORead | ScriptPermissionFlags.IOWrite))
			{
				dir.Add("IO", root.IO);
			}
#if CREATOR
			if (script.PermissionFlags.HasFlag(ScriptPermissionFlags.ContextAccess))
			{
				dir.Add("Context", root.CreatorContext);
				dir.Add("Addons", root.CreatorContext.Addons);
				dir.Add("Selections", root.CreatorContext.Selections);
				dir.Add("History", root.CreatorContext.History);
				dir.Add("CreatorGUI", root.CreatorContext.GUIOverlay);
				dir["Camera"] = root.CreatorContext.Freelook;
			}
#endif
		}

		return dir;
	}


#pragma warning disable IL2114 // 'DynamicallyAccessedMembersAttribute' on a type or one of its base types references a member which has 'DynamicallyAccessedMembersAttribute' requirements.
	internal static PropertyInfo? GetScriptPropertyOfName(
#pragma warning restore IL2114 // 'DynamicallyAccessedMembersAttribute' on a type or one of its base types references a member which has 'DynamicallyAccessedMembersAttribute' requirements.
		[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type type,
		string name,
		bool compat = false)
	{
		CacheKey cacheKey = new() { Type = type, Key = name, IsCompatibility = compat };

		// Try to get from cache first
		if (_propertyCache.TryGetValue(cacheKey, out PropertyInfo? cached))
			return cached;

		PropertyInfo? result = null;

		PropertyInfo[] props = _publicPropertiesCache.GetOrAdd(type, static t =>
		t.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy));

		if (!compat)
		{
			result = props.FirstOrDefault(p =>
				p.IsDefined(typeof(ScriptPropertyAttribute), false) &&
				p.Name == name);
		}
		else
		{
			// try legacy properties first
			// and then case-insensitive ScriptPropertyAttribute
			result = props.FirstOrDefault(p =>
			{
				ScriptLegacyPropertyAttribute? legacyAttr = p.GetCustomAttribute<ScriptLegacyPropertyAttribute>();
				return legacyAttr != null &&
					   legacyAttr.PropertyName.Equals(name, StringComparison.OrdinalIgnoreCase);
			}) ?? props.FirstOrDefault(p =>
					p.GetCustomAttribute<ScriptPropertyAttribute>() is { NativeOnly: false } &&
					p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
		}

		// Cache result
		if (_propertyCache.Count < MaxReflectionCacheEntries)
			_propertyCache.TryAdd(cacheKey, result);

		return result;
	}

	public static void FreePTCallback(PTCallback action)
	{
		ArgumentNullException.ThrowIfNull(action);
		action.ReleaseProviderResources();
	}

#pragma warning disable IL2114 // 'DynamicallyAccessedMembersAttribute' on a type or one of its base types references a member which has 'DynamicallyAccessedMembersAttribute' requirements.
	internal static (MethodInfo Method, ScriptMetamethodAttribute Attribute)[] GetMetamethods(
#pragma warning restore IL2114 // 'DynamicallyAccessedMembersAttribute' on a type or one of its base types references a member which has 'DynamicallyAccessedMembersAttribute' requirements.
			[DynamicallyAccessedMembers(DynamicallyAccessedTypes)] Type type)
	{
		// Try to get from cache first
		if (_metaMethodCache.TryGetValue(type, out (MethodInfo, ScriptMetamethodAttribute)[]? cached))
			return cached;

		(MethodInfo, ScriptMetamethodAttribute)[] metamethods = [.. type
			.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy)
			.Select(m => (Method: m, Attribute: m.GetCustomAttribute<ScriptMetamethodAttribute>(true)!))
			.Where(t => t.Attribute != null)];

		_metaMethodCache.TryAdd(type, metamethods);

		return metamethods;
	}


	internal static bool IsObjectConvertible(object? arg, Type targetType)
	{
		if (arg == null)
			return !targetType.IsValueType || Nullable.GetUnderlyingType(targetType) != null;

		if (targetType == typeof(object)) return true;

		Type argType = arg.GetType();
		if (argType == targetType) return true;
		if (targetType.IsAssignableFrom(argType)) return true;
		if (ProxyMap.TryGetValue(argType, out Type? proxyType) && targetType == proxyType) return true;
		if (arg is IScriptGDObject scriptValue && targetType.IsInstanceOfType(scriptValue.ToGDClass())) return true;

		// unwrap Nullable and check the inner type
		Type underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;

		// double to string
		if (targetType == typeof(string) && arg is IConvertible)
			return true;

		// Named Roblox enum items are resolved by name, not Roblox ordinals.
		if (underlying.IsEnum)
		{
			if (arg is string name) return Enum.TryParse(underlying, name, true, out _);
			if (arg is RobloxEnumItem item) return Enum.TryParse(underlying, item.Name, true, out _);
			if (arg is not (int or long or short or byte or double)) return false;
			try
			{
				_ = Convert.ToInt32(arg, CultureInfo.InvariantCulture);
				return true;
			}
			catch (Exception exception) when (exception is OverflowException or FormatException or InvalidCastException)
			{
				return false;
			}
		}

		// Numeric widening from double
		if (arg is double number)
		{
			if (!double.IsFinite(number)) return false;
			if (underlying == typeof(float)) return number <= float.MaxValue && number >= -float.MaxValue;
			if (underlying == typeof(int)) return number >= int.MinValue && number <= int.MaxValue;
			if (underlying == typeof(long)) return number >= -9223372036854775808d && number < 9223372036854775808d;
			if (underlying == typeof(uint)) return number >= 0d && number < 4294967296d;
			if (underlying == typeof(short)) return number >= short.MinValue && number <= short.MaxValue;
		}

		// Array target, check element type compatibility
		if (targetType.IsArray && arg is object[] objArr)
		{
			Type? elemType = targetType.GetElementType();
			if (elemType == null) return false;
			for (int i = 0; i < objArr.Length; i++)
				if (!IsObjectConvertible(objArr[i], elemType)) return false;
			return true;
		}

		// Empty array to dictionary
		if (arg is Array { Length: 0 } && typeof(IDictionary).IsAssignableFrom(targetType))
			return true;

		// Empty dictionary to array
		if (arg is IDictionary { Count: 0 } && targetType.IsArray)
			return true;

		// Dictionary to dictionary
		if (arg is IDictionary srcDict && typeof(IDictionary).IsAssignableFrom(targetType))
		{
			if (!targetType.IsGenericType) return true;
			Type[] ga = _genericArgumentsCache.GetOrAdd(targetType, static type => type.GetGenericArguments());
			if (ga.Length != 2) return true;
			Type keyType = ga[0], valType = ga[1];
			foreach (DictionaryEntry entry in srcDict)
			{
				if (entry.Key == null || !IsObjectConvertible(entry.Key, keyType)) return false;
				if (!IsObjectConvertible(entry.Value, valType)) return false;
			}
			return true;
		}

		// string to double
		if (arg is string s)
		{
			if (underlying == typeof(int)) return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
			if (underlying == typeof(long)) return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
			if (underlying == typeof(short)) return short.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
			if (underlying == typeof(float)) return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedFloat) && float.IsFinite(parsedFloat);
			if (underlying == typeof(double)) return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedDouble) && double.IsFinite(parsedDouble);
		}

		// IConvertible is only a candidate conversion when the actual invariant
		// conversion succeeds. Type membership alone incorrectly accepts strings
		// such as "hello" for bool/int parameters and causes overload misselection.
		if (arg is IConvertible && typeof(IConvertible).IsAssignableFrom(underlying))
		{
			try
			{
				_ = Convert.ChangeType(arg, underlying, CultureInfo.InvariantCulture);
				return true;
			}
			catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException)
			{
				return false;
			}
		}

		return false;
	}

	internal static object? ConvertToPropertyType(object? value, Type targetType)
	{
		if (value == null)
			return null;

		// If types already match, return as-is
		if (targetType.IsInstanceOfType(value))
			return value;
		if (value is IScriptGDObject scriptValue)
		{
			object godotValue = scriptValue.ToGDClass();
			if (targetType.IsInstanceOfType(godotValue)) return godotValue;
		}
		if (value is Vector2 vector2 && targetType == typeof(PTVector2)) return PTVector2.FromGDClass(vector2);
		if (value is Vector3 vector3 && targetType == typeof(PTVector3)) return PTVector3.FromGDClass(vector3);
		if (value is Color color && targetType == typeof(PTColor)) return PTColor.FromGDClass(color);
		if (value is Quaternion quaternion && targetType == typeof(PTQuaternion)) return PTQuaternion.FromGDClass(quaternion);
		if (value is Aabb bounds && targetType == typeof(PTBounds)) return PTBounds.FromGDClass(bounds);
		if (value is Variant variant && targetType == typeof(PTVariant)) return PTVariant.FromGDClass(variant);

		// If targetType is a dictionary and value is an empty array, create an empty dictionary instance
		if (value is Array arr && arr.Length == 0)
		{
			if (typeof(IDictionary).IsAssignableFrom(targetType))
			{
				return CreateInstanceForType(targetType);
			}

			if (targetType.IsGenericType && targetType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
			{
				return CreateInstanceForType(targetType);
			}
		}

		// If targetType is an array and value is an empty dictionary, create an empty array instance
		if (value is IDictionary emptyDict && emptyDict.Count == 0 && targetType.IsArray)
		{
			Type? targetElementType = targetType.GetElementType();
			if (targetElementType != null)
				return ConvertListToArray([], targetElementType);
		}

		// Both Dictionary, try convert
		if (value is IDictionary sourceDict && typeof(IDictionary).IsAssignableFrom(targetType))
		{
			Type? targetKeyType = null;
			Type? targetValueType = null;

			if (targetType.IsGenericType)
			{
				Type[] genericArgs = _genericArgumentsCache.GetOrAdd(targetType, static type => type.GetGenericArguments());
				if (genericArgs.Length == 2)
				{
					targetKeyType = genericArgs[0];
					targetValueType = genericArgs[1];
				}
			}

			if (CreateInstanceForType(targetType) is not IDictionary targetDict)
				return null;

			// Convert and copy each key-value pair
			foreach (DictionaryEntry entry in sourceDict)
			{
				object? convertedKey = entry.Key;
				object? convertedValue = entry.Value;

				// Convert key if target key type is known
				if (targetKeyType != null && entry.Key != null)
				{
					convertedKey = ConvertToPropertyType(entry.Key, targetKeyType);
				}

				// Convert value if target value type is known
				if (targetValueType != null && entry.Value != null)
				{
					convertedValue = ConvertToPropertyType(entry.Value, targetValueType);
				}

				if (convertedKey != null)
				{
					targetDict[convertedKey] = convertedValue;
				}
			}

			return targetDict;
		}

		// Handle object[] with uniform types
		if (value is object[] objectArray && targetType.IsArray)
		{
			Type? targetElementType = targetType.GetElementType();
			if (targetElementType == null)
				return null;

			// If all elements are compatible, create a typed array
			bool convertible = true;
			for (int i = 0; i < objectArray.Length; i++)
			{
				if (IsObjectConvertible(objectArray[i], targetElementType)) continue;
				convertible = false;
				break;
			}
			if (convertible)
			{
				Array convertedArray = Array.CreateInstance(targetElementType, objectArray.Length);
				for (int i = 0; i < objectArray.Length; i++)
				{
					object? convertedElement = ConvertToPropertyType(objectArray[i], targetElementType);
					convertedArray.SetValue(convertedElement, i);
				}
				return convertedArray;
			}
		}

		// Handle nullable types
		Type underlayingType = Nullable.GetUnderlyingType(targetType) ?? targetType;
		if (value is RobloxScriptUDim robloxUDim && underlayingType == typeof(UIScale))
			return new UIScale(robloxUDim.Offset, robloxUDim.Scale);

		if (underlayingType.IsEnum)
		{
			// Roblox EnumItem ordinals are not Polytoria enum ordinals. Resolve
			// names before numeric conversion, including legacy string assignments.
			string? enumName = value is RobloxEnumItem item ? item.Name : value as string;
			if (enumName != null) return Enum.Parse(underlayingType, enumName, true);
			return Enum.ToObject(underlayingType, Convert.ToInt32(value, CultureInfo.InvariantCulture));
		}

		// Handle common numeric conversions
		if (value is double doubleValue)
		{
			if (underlayingType == typeof(float))
				return (float)doubleValue;
			if (underlayingType == typeof(int))
				return (int)doubleValue;
			if (underlayingType == typeof(long))
				return (long)doubleValue;
			if (underlayingType == typeof(uint))
				return (uint)doubleValue;
			if (underlayingType == typeof(short))
				return (short)doubleValue;
		}

		try
		{
			return Convert.ChangeType(value, underlayingType, CultureInfo.InvariantCulture);
		}
		catch
		{
			if (Globals.IsBetaBuild)
			{
				throw new Exception("Property type is invalid, tried to convert " + value.GetType().Name + " to " + targetType.Name);
			}
			else
			{
				throw new Exception("Property type is invalid");
			}
		}
	}

	internal static bool IsAsyncMethod(MethodInfo method)
	{
		// Task<T>-returning compatibility facades are often thin, non-async
		// wrappers (WaitForChild, LoadAsset, pass checks). They still must yield
		// Luau and unwrap their result instead of exposing a CLR Task userdata.
		if (typeof(Task).IsAssignableFrom(method.ReturnType)) return true;
		Type attType = typeof(AsyncStateMachineAttribute);

		// Obtain the custom attribute for the method.
		// The value returned contains the StateMachineType property.
		// Null is returned if the attribute isn't present for the method.
		AsyncStateMachineAttribute? attrib = (AsyncStateMachineAttribute?)method.GetCustomAttribute(attType);

		return attrib != null;
	}

#pragma warning disable IL2114 // 'DynamicallyAccessedMembersAttribute' on a type or one of its base types references a member which has 'DynamicallyAccessedMembersAttribute' requirements.
	internal static MethodsCacheData ResolveMethods([DynamicallyAccessedMembers(DynamicallyAccessedTypes)] Type type, string key, bool compatibility)
#pragma warning restore IL2114 // 'DynamicallyAccessedMembersAttribute' on a type or one of its base types references a member which has 'DynamicallyAccessedMembersAttribute' requirements.
	{
		CacheKey cacheKey = new() { Type = type, Key = key, IsCompatibility = compatibility };

		if (_methodsCache.TryGetValue(cacheKey, out MethodsCacheData cached))
		{
			return cached;
		}

		// Get all methods once
		MethodInfo[] methods = _publicMethodsCache.GetOrAdd(type, static t => t.GetMethods(
			BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy));

		MethodInfo[] methodInfos = compatibility
			? methods.Where(m =>
				m.IsDefined(typeof(ScriptLegacyMethodAttribute)) &&
				m.GetCustomAttribute<ScriptLegacyMethodAttribute>()?.MethodName?.Equals(key, StringComparison.OrdinalIgnoreCase) == true).ToArray()
			: methods.Where(m =>
				m.IsDefined(typeof(ScriptMethodAttribute)) &&
				(m.Name.Equals(key) ||
				 m.GetCustomAttribute<ScriptMethodAttribute>()?.MethodName == key)).ToArray();

		if (compatibility && methodInfos.Length == 0)
		{
			methodInfos = methods.Where(m =>
				m.IsDefined(typeof(ScriptMethodAttribute)) &&
				(m.Name.Equals(key, StringComparison.OrdinalIgnoreCase) ||
				 m.GetCustomAttribute<ScriptMethodAttribute>()?.MethodName?.Equals(key, StringComparison.OrdinalIgnoreCase) == true)).ToArray();
		}

		bool convertParamsToGD = false, getParamsAsFunction = false, semiStatic = false;
		foreach (MethodInfo method in methodInfos)
		{
			foreach (ScriptMethodAttribute attribute in method.GetCustomAttributes<ScriptMethodAttribute>())
			{
				convertParamsToGD |= attribute.ConvertParamsToGD == true;
				getParamsAsFunction |= attribute.GetParamsAsFunction == true;
				semiStatic |= attribute.SemiStatic == true;
			}
			foreach (ScriptLegacyMethodAttribute attribute in method.GetCustomAttributes<ScriptLegacyMethodAttribute>())
			{
				convertParamsToGD |= attribute.ConvertParamsToGD == true;
				getParamsAsFunction |= attribute.GetParamsAsFunction == true;
			}
		}

		MethodsCacheData cacheData = new()
		{
			Methods = methodInfos,
			ConvertParamsToGD = convertParamsToGD,
			GetParamsAsFunction = getParamsAsFunction,
			SemiStatic = semiStatic,
		};

		if (_methodsCache.Count < MaxReflectionCacheEntries)
			_methodsCache[cacheKey] = cacheData;

		return cacheData;
	}

	// --------------- HANDLE INSTANCE FOR TYPES ---------------
	internal static object CreateInstanceForType(Type targetType)
	{
		// Instance types
		if (targetType == typeof(Instance))
			return new Instance();
		if (targetType == typeof(Physical))
			return new Physical();
		if (targetType == typeof(Dynamic))
			return new Dynamic();
		if (targetType == typeof(Environment.RayResult))
			return new Environment.RayResult();

		// Data types
		if (targetType == typeof(HttpResponseData))
			return new HttpResponseData();

		// Primitive types
		if (targetType == typeof(int))
			return 0;
		if (targetType == typeof(string))
			return string.Empty;

		// Dictionary types
		else if (targetType == typeof(Dictionary<string, int>))
			return new Dictionary<string, int>();
		else if (targetType == typeof(Dictionary<string, string>))
			return new Dictionary<string, string>();
		else if (targetType == typeof(Dictionary<string, object>))
			return new Dictionary<string, object>();
		else if (targetType == typeof(Dictionary<object, object>))
			return new Dictionary<object, object>();
		else if (targetType == typeof(Dictionary<int, string>))
			return new Dictionary<int, string>();

		throw new NotSupportedException($"INTERNAL BUG: CreateInstanceForType: Type {targetType} is not supported in AOT");
	}

	internal static object ConvertListToArray(List<object> list, Type elementType)
	{
		// Handle specific types explicitly for AOT compatibility
		if (elementType == typeof(int))
		{
			return list.Cast<int>().ToArray();
		}
		else if (elementType == typeof(string))
		{
			return list.Cast<string>().ToArray();
		}
		else if (elementType == typeof(double))
		{
			return list.Cast<double>().ToArray();
		}
		else if (elementType == typeof(float))
		{
			return list.Cast<float>().ToArray();
		}
		else if (elementType == typeof(bool))
		{
			return list.Cast<bool>().ToArray();
		}
		else if (elementType == typeof(long))
		{
			return list.Cast<long>().ToArray();
		}
		else if (elementType == typeof(uint))
		{
			return list.Cast<uint>().ToArray();
		}
		else if (elementType == typeof(object))
		{
			return list.ToArray();
		}

		// Instance types
		else if (elementType == typeof(NetworkedObject))
		{
			return list.Cast<NetworkedObject>().ToArray();
		}
		else if (elementType == typeof(Instance))
		{
			return list.Cast<Instance>().ToArray();
		}
		else if (elementType == typeof(Physical))
		{
			return list.Cast<Physical>().ToArray();
		}
		else if (elementType == typeof(Dynamic))
		{
			return list.Cast<Dynamic>().ToArray();
		}
		else if (elementType == typeof(Player))
		{
			return list.Cast<Player>().ToArray();
		}
#if CREATOR
		else if (elementType == typeof(CreatorAddons.AddonPermissionEnum))
		{
			return list.Cast<CreatorAddons.AddonPermissionEnum>().ToArray();
		}
#endif
		else if (elementType == typeof(ShadowLayer))
		{
			ShadowLayer[] arr = new ShadowLayer[list.Count];
			for (int i = 0; i < list.Count; i++)
				arr[i] = (ShadowLayer)list[i];
			return arr;
		}

		throw new NotSupportedException($"INTERNAL BUG: ConvertListToArray: Array element type {elementType} is not supported in AOT");
	}

	public struct MethodsCacheData
	{
		public MethodInfo[] Methods;
		public bool ConvertParamsToGD;
		public bool GetParamsAsFunction;
		public bool SemiStatic;
	}

	private struct CacheKey : IEquatable<CacheKey>
	{
		public Type Type;
		public string Key;
		public bool IsCompatibility;

		public readonly bool Equals(CacheKey other)
		{
			return Type == other.Type &&
				   Key.Equals(other.Key, IsCompatibility ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
				   IsCompatibility == other.IsCompatibility;
		}

		public override readonly bool Equals(object? obj)
		{
			return obj is CacheKey other && Equals(other);
		}

		public override readonly int GetHashCode()
		{
			StringComparer comparer = IsCompatibility ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
			return HashCode.Combine(
				Type,
				comparer.GetHashCode(Key),
				IsCompatibility
			);
		}
	}
}
