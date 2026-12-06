// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Data;
using Polytoria.Datamodel.Resources;
using Polytoria.Compatibility.Roblox;
using Polytoria.Shared;
using Polytoria.Scripting.Datatypes;
using Polytoria.Utils;
using Polytoria.Utils.Compression;
using Polytoria.Utils.DTOs;
using Semver;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Polytoria.Formats;

public static partial class PolyFormat
{
	private static readonly bool ProfileWorldLoad = System.Environment.GetEnvironmentVariable("HANNABON_PROFILE_WORLD_LOAD") == "1";
	[ThreadStatic] private static WorldLoadProfile? _worldLoadProfile;
	private sealed class WorldLoadProfile
	{
		internal readonly long Started = Stopwatch.GetTimestamp();
		internal readonly long Allocated = GC.GetAllocatedBytesForCurrentThread();
		internal long ReadTicks, DecompressTicks, DeserializeTicks, ConstructionTicks, PropertyGateTicks, ReferenceTicks, ReadyTicks;
		internal long ObjectSetups, PropertyValues, ReferenceBindings, ReadyCalls, LinkedModels;
		internal readonly Dictionary<string, (long Count, long Ticks)> Classes = new(StringComparer.Ordinal);
		internal static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
		internal void ClassSetup(string name, long started)
		{
			var prior = Classes.GetValueOrDefault(name);
			Classes[name] = (prior.Count + 1, prior.Ticks + Stopwatch.GetTimestamp() - started);
			ObjectSetups++;
		}
		internal void Report(bool completed, int bytes)
		{
			var top = new JsonArray();
			foreach (var row in Classes.OrderByDescending(item => item.Value.Ticks).Take(10))
				top.Add(new JsonObject { ["class"] = row.Key, ["count"] = row.Value.Count, ["setupMs"] = Ms(row.Value.Ticks) });
			var summary = new JsonObject
			{
				["completed"] = completed, ["inputBytes"] = bytes, ["wallMs"] = Ms(Stopwatch.GetTimestamp() - Started),
				["readInclusiveMs"] = Ms(ReadTicks), ["decompressMs"] = Ms(DecompressTicks), ["deserializeMs"] = Ms(DeserializeTicks),
				["constructionInclusiveMs"] = Ms(ConstructionTicks), ["propertyGateMs"] = Ms(PropertyGateTicks),
				["referenceResolveMs"] = Ms(ReferenceTicks), ["readyMs"] = Ms(ReadyTicks),
				["objectSetups"] = ObjectSetups, ["propertyValues"] = PropertyValues,
				["referenceBindings"] = ReferenceBindings, ["readyCalls"] = ReadyCalls, ["linkedModels"] = LinkedModels,
				["allocatedBytesCurrentThread"] = GC.GetAllocatedBytesForCurrentThread() - Allocated,
				["topClassSetup"] = top,
				["scope"] = "Synchronous .poly load; construction includes reference/Ready phases; class setup excludes child traversal and Ready, but linked-model setup may include nested loading; deferred world-ready physics is outside this measurement"
			};
			GD.Print("HANNABON_WORLD_LOAD_PROFILE " + summary.ToJsonString());
		}
	}
	public sealed record PropertyGateIssue(string ClassName, string PropertyName, string Reason, int Count);

	/// <summary>Audit a compiled world against the same metadata gate used by LoadProperties.</summary>
	public static IReadOnlyList<PropertyGateIssue> AuditPropertyGate(PolyRootData data)
	{
		Dictionary<string, Type> classes = typeof(NetworkedObject).Assembly.GetTypes()
			.Where(type => !type.IsAbstract && typeof(NetworkedObject).IsAssignableFrom(type))
			.GroupBy(type => type.Name, StringComparer.Ordinal)
			.ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
		Dictionary<(string ClassName, string PropertyName, string Reason), int> issues = [];
		Stack<PolyObject> pending = new(data.Objects.Concat(data.NonInstanceObjects));
		while (pending.Count > 0)
		{
			PolyObject node = pending.Pop();
			foreach (PolyObject child in node.Children) pending.Push(child);
			string className = ConvertClassName(node.ClassName);
			if (!classes.TryGetValue(className, out Type? type))
			{
				Add("class-unavailable", "*");
				continue;
			}
			Dictionary<string, DatamodelMetaProp> metadata = DatamodelMetaRegistry.GetProps(type);
			foreach (string name in node.Properties.Keys)
			{
				if (!metadata.TryGetValue(name, out DatamodelMetaProp? property)) Add("property-unregistered", name);
				else if (!(property.IsEditable || property.HasSaveInclude)) Add("property-not-loadable", name);
				else if (!property.Property.CanWrite) Add("property-readonly", name);
			}
			void Add(string reason, string propertyName)
			{
				var key = (className, propertyName, reason);
				issues[key] = issues.GetValueOrDefault(key) + 1;
			}
		}
		return issues.Select(pair => new PropertyGateIssue(pair.Key.ClassName, pair.Key.PropertyName,
			pair.Key.Reason, pair.Value))
			.OrderByDescending(issue => issue.Count).ThenBy(issue => issue.ClassName, StringComparer.Ordinal)
			.ThenBy(issue => issue.PropertyName, StringComparer.Ordinal).ToArray();
	}

	public static object? SerializePropValue(object? propValue)
	{
		if (propValue == null) return null;

		Type propType = propValue.GetType();

		if (propType.IsEnum)
		{
			// Enums serialized as int
			int intValue = Convert.ToInt32(propValue);
			return intValue;
		}

		return propValue;
	}

	public static object? DeserializePropValue(object? data, Type targetType)
	{
		if (data == null) return null;

		if (data is JsonElement jsonElement)
		{
			return DeserializeJsonElement(jsonElement, targetType);
		}

		if (targetType.IsEnum)
		{
			int enumValue = (int)data;
			if (Enum.IsDefined(targetType, enumValue))
			{
				return Enum.ToObject(targetType, enumValue);
			}
		}

		return data;
	}

	private static object? DeserializeJsonElement(JsonElement element, Type targetType)
	{
		if (targetType == typeof(string) && RobloxBinaryString.TryRead(element, out byte[] binaryBytes))
			return new RobloxBinaryString(binaryBytes).Text;
		// Historical normalized worlds contain source-shaped Vector2 objects;
		// newly compiled worlds use the native array converter. Accept both at
		// the shared loader seam without coercing a vector into a scalar.
		if (targetType == typeof(Vector2) && element.ValueKind == JsonValueKind.Object
			&& element.TryGetProperty("x", out var x) && element.TryGetProperty("y", out var y)
			&& x.TryGetSingle(out float vx) && y.TryGetSingle(out float vy)
			&& float.IsFinite(vx) && float.IsFinite(vy)) return new Vector2(vx, vy);
		if (targetType == typeof(string) && element.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
			return element.ToString();
		if (targetType.IsEnum)
		{
			switch (element.ValueKind)
			{
				case JsonValueKind.String:
					{
						string? enumValue = element.GetString();
						if (enumValue != null && Enum.TryParse(targetType, enumValue, ignoreCase: true, out object? parsed))
						{
							return parsed;
						}
						break;
					}
				case JsonValueKind.Number:
					{
						int enumValue = element.GetInt32();
						if (Enum.IsDefined(targetType, enumValue))
						{
							return Enum.ToObject(targetType, enumValue);
						}
						break;
					}
			}

			throw new JsonException($"Cannot deserialize enum {targetType.Name} from {element.ValueKind}.");
		}

		switch (element.ValueKind)
		{
			case JsonValueKind.String:
				if (targetType == typeof(Color))
				return JsonSerializer.Deserialize(element, PolyJSONGenerationContext.Default.Color);
				if (targetType == typeof(PTColor))
				{
				Color color = JsonSerializer.Deserialize(element, PolyJSONGenerationContext.Default.Color);
					return PTColor.FromGDClass(color);
				}
				break;
			case JsonValueKind.Array:
				// Handle Vector arrays
				if (targetType == typeof(Vector2))
				return JsonSerializer.Deserialize(element, PolyJSONGenerationContext.Default.Vector2);
				if (targetType == typeof(Vector3))
				return JsonSerializer.Deserialize(element, PolyJSONGenerationContext.Default.Vector3);
				if (targetType == typeof(Quaternion))
				return JsonSerializer.Deserialize(element, PolyJSONGenerationContext.Default.Quaternion);
				if (targetType == typeof(Variant))
				return JsonSerializer.Deserialize(element, PolyJSONGenerationContext.Default.Variant);
				if (targetType == typeof(Transform3D))
				return JsonSerializer.Deserialize(element, PolyJSONGenerationContext.Default.Transform3D);
				break;
		}

		try
		{
			JsonTypeInfo? typeInfo = PolyJSONGenerationContext.Default.GetTypeInfo(targetType);
			if (typeInfo != null)
			{
				return JsonSerializer.Deserialize(element, typeInfo);
			}
			else
			{
				throw new JsonException($"No world-property JSON type metadata for {targetType.Name}.");
			}
		}
		catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
		{
			throw new JsonException($"Cannot deserialize {targetType.Name} from {element.ValueKind}.", ex);
		}
	}

	public static PolyRootData ReadRootDataBytes(byte[] content)
	{
		if (content.Length == 0) return new();
		if (_worldLoadProfile is { } profile)
		{
			ReadOnlySpan<byte> json = content;
			if (content[0] != 0x7B)
			{
				long decompressStarted = Stopwatch.GetTimestamp();
				try { json = ZstdCompressionUtils.DecompressToSpan(content); }
				finally { profile.DecompressTicks += Stopwatch.GetTimestamp() - decompressStarted; }
			}
			long deserializeStarted = Stopwatch.GetTimestamp();
			try { return JsonSerializer.Deserialize(json, PolyJSONGenerationContext.Default.PolyRootData); }
			finally { profile.DeserializeTicks += Stopwatch.GetTimestamp() - deserializeStarted; }
		}

		// Deserialize synchronously; callers own any scheduling boundary.
		if (content[0] == 0x7B)
		{
			// Uncompressed
			return JsonSerializer.Deserialize(content, PolyJSONGenerationContext.Default.PolyRootData);
		}
		else
		{
			// Compressed
			return JsonSerializer.Deserialize(ZstdCompressionUtils.DecompressToSpan(content), PolyJSONGenerationContext.Default.PolyRootData);
		}
	}

	public static Instance? LoadModel(World root, byte[] content, NetworkedObject? parent = null, PolyObject? overrides = null, PolyLoadContext? globalLoadContext = null, PolyLoadContext? subLoadContext = null)
	{
		PolyRootData data = ReadRootDataBytes(content);
		return LoadModelFromRootData(root, data, parent, overrides, globalLoadContext, subLoadContext);
	}

	public static Instance? LoadModelFromRootData(World root, PolyRootData data, NetworkedObject? parent = null, PolyObject? overrides = null, PolyLoadContext? globalLoadContext = null, PolyLoadContext? subLoadContext = null)
	{
		parent ??= root.TemporaryContainer;
		PolyLoadContext context = new() { RootData = data, Root = root, LoadType = data.FileType, IndexToFile = subLoadContext?.IndexToFile ?? [], AssignModelRoot = globalLoadContext?.AssignModelRoot ?? true };

		if (globalLoadContext != null)
		{
			context.LoadingModelChain = globalLoadContext.LoadingModelChain;
		}

		if (data.FileType == PolyFileType.Model)
		{
			foreach (PolyObject item in data.NonInstanceObjects)
			{
				FromPolyObject(item, context);
			}

			context.IsRootHint = true;

			// No need same name checking on models
			context.DoParentCheck = false;
			context.InsertChild = false;

			PolyObject rootObj = data.Objects[0];

			NetworkedObject? netObj = FromPolyObject(rootObj, context, parent);

			if (netObj is Instance rootInstance)
			{
				if (context.AssignModelRoot)
				{
					context.ModelRoot = rootInstance;
				}
				context.InsertChild = true;

				// Add childs
				foreach (PolyObject child in rootObj.Children)
				{
					FromPolyObject(child, context, netObj);
				}
			}

			if (netObj is Instance i)
			{
				if (overrides != null && globalLoadContext != null)
				{
					LoadEditableOverrides(overrides, i, context, globalLoadContext);
				}
				if (rootObj.LinkedModel != null)
				{
					i.LinkedModel = root.Assets.GetFileLinkByID(rootObj.LinkedModel);
				}
				i.InvokePropReady();
				return i;
			}
			return null;
		}
		else
		{
			throw new NotImplementedException("Unsupported file type");
		}
	}

	public static void InjectModelData(PolyRootData data, Instance to)
	{
		PolyLoadContext context = new() { RootData = data, Root = to.Root, LoadType = data.FileType, ModelRoot = to };

		if (data.FileType == PolyFileType.Model)
		{
			foreach (PolyObject item in data.NonInstanceObjects)
			{
				FromPolyObject(item, context);
			}

			foreach (Instance item in to.GetChildren())
			{
				// Check if is extra
				if (item.ModelRoot == to)
				{
					item.DeleteNow();
				}
			}

			if (data.Objects.Length < 0) return;

			PolyObject targetObj = data.Objects[0];

			// No need same name checking on models
			context.DoParentCheck = false;

			foreach (PolyObject item in targetObj.Children)
			{
				FromPolyObject(item, context, to);
			}
		}
		else
		{
			throw new NotImplementedException("Unsupported file type");
		}
	}

	public static void LoadWorld(World root, byte[] rawdata, bool forceMigrateCords = false)
	{
		// Empty world file
		if (rawdata.Length == 0) return;

		WorldLoadProfile? previous = _worldLoadProfile;
		WorldLoadProfile? profile = ProfileWorldLoad && previous == null ? new() : null;
		if (profile != null) _worldLoadProfile = profile;
		bool completed = false;
		try
		{
			long readStarted = profile != null ? Stopwatch.GetTimestamp() : 0;
			PolyRootData data;
			try { data = ReadRootDataBytes(rawdata); }
			finally { if (profile != null) profile.ReadTicks += Stopwatch.GetTimestamp() - readStarted; }
			long constructionStarted = profile != null ? Stopwatch.GetTimestamp() : 0;
			try { InternalLoadWorld(root, data, forceMigrateCords); completed = true; }
			finally { if (profile != null) profile.ConstructionTicks += Stopwatch.GetTimestamp() - constructionStarted; }
		}
		finally
		{
			_worldLoadProfile = previous;
			profile?.Report(completed, rawdata.Length);
		}
	}

	/// <summary>
	/// Loads an already-compiled world through the same lifecycle and deferred
	/// reference resolver as native .poly files. Importers do not need to perform
	/// a wasteful serialize/read round trip or maintain a second scene loader.
	/// </summary>
	public static PolyLoadContext LoadWorldFromRootData(World root, PolyRootData data, bool forceMigrateCords = false)
	{
		return InternalLoadWorld(root, data, forceMigrateCords);
	}

	private static PolyLoadContext InternalLoadWorld(World root, PolyRootData data, bool forceMigrateCords = false)
	{
		if (data.Version?.Contains("roblox-compat", StringComparison.OrdinalIgnoreCase) == true)
		{
			long gateStarted = _worldLoadProfile != null ? Stopwatch.GetTimestamp() : 0;
			IReadOnlyList<PropertyGateIssue> issues;
			try { issues = AuditPropertyGate(data); }
			finally { if (_worldLoadProfile is { } profile) profile.PropertyGateTicks += Stopwatch.GetTimestamp() - gateStarted; }
			if (issues.Count > 0)
				throw new InvalidDataException("Roblox world contains properties rejected by the native loader: " +
					string.Join(", ", issues.Take(12).Select(issue =>
						$"{issue.ClassName}.{issue.PropertyName} {issue.Reason} ({issue.Count})")));
		}
		Stopwatch sw = new();
		sw.Start();
		PolyLoadContext context = new()
		{
			RootData = data, Root = root, ForceCordMigration = forceMigrateCords,
			ReusableWorldChildren = new(root.Children)
		};

		// Empty world
		if (data.Objects == null || data.Objects.Length == 0) return context;
		if (data.FileType != PolyFileType.World) return context;
		root.IsRobloxCompatibilityWorld = data.Version?.Contains("roblox-compat", StringComparison.OrdinalIgnoreCase) == true;
		// Converted worlds need Roblox character facades regardless of transport
		// or whether they were opened through the solo-test entry point.
		if (root.IsRobloxCompatibilityWorld) root.IsLegacyWorld = true;

		if (data.Version?.Contains("roblox-compat", StringComparison.OrdinalIgnoreCase) == true)
		{
			// Native Polytoria defaults (jump 36, gravity 85, Shift sprint 25)
			// are not Roblox defaults. Establish the compatibility baseline before
			// loading source properties, so explicit map settings still win.
			root.PlayerDefaults.WalkSpeed = 16f;
			root.PlayerDefaults.JumpPower = 50f;
			root.PlayerDefaults.SprintSpeed = 0f;
			root.Environment.Gravity = new Vector3(0, -196.2f, 0);
		}
		PolyObject rootObj = data.Objects[0];
		LoadProperties(rootObj, root, context);

		foreach (PolyObject item in data.NonInstanceObjects)
		{
			FromPolyObject(item, context);
		}

		foreach (PolyObject item in rootObj.Children)
		{
			FromPolyObject(item, context, root);
		}
		if (data.Version?.Contains("roblox-compat", StringComparison.OrdinalIgnoreCase) == true)
		{
			HashSet<NetworkedObject> uniqueTargets = new(ReferenceEqualityComparer.Instance);
			foreach (NetworkedObject target in context.SpawnedObjects.Values)
				if (!uniqueTargets.Add(target))
					throw new InvalidDataException("Roblox world loader merged distinct source objects into one native instance.");
		}
		PT.Print($"Loaded .poly world objects: source={CountPolyObjects(rootObj)}, admitted={context.SpawnedObjects.Count + 1}");

		return context;
	}

	public static NetworkedObject? FromPolyObject(PolyObject obj, PolyLoadContext loadContext, NetworkedObject? parent = null)
	{
		string className = ConvertClassName(obj.ClassName);

		// Prevent spawning player
		if (className == "Player") return null;
		WorldLoadProfile? profile = _worldLoadProfile;
		long classStarted = profile != null ? Stopwatch.GetTimestamp() : 0;

		bool hasParent;
		bool isModelRoot = loadContext.IsRootHint;
		bool skipChildren = false;

		loadContext.IsRootHint = false;

		NetworkedObject? netObj;
		Instance? existing = null;

		if (loadContext.DoParentCheck && parent is World preI)
		{
			existing = preI.FindChild(obj.Name);
		}

		if (obj.LinkedModel != null && !isModelRoot)
		{
			if (profile != null) profile.LinkedModels++;
			if (loadContext.LoadingModelChain.Contains(obj.LinkedModel))
			{
				PT.PrintWarn($"Circular reference detected at {obj.LinkedModel}, model not loaded.");
				return null;
			}

			byte[]? linkedModelData = loadContext.Root.IO.ReadBytesFromID(obj.LinkedModel);
			if (linkedModelData == null)
			{
				PT.PrintErr("Failed to load linked model: ", obj.LinkedModel);
				return null;
			}

			if (!loadContext.LoadedModel.TryGetValue(obj.LinkedModel, out PolyRootData data))
			{
				data = ReadRootDataBytes(linkedModelData);
				loadContext.LoadedModel[obj.LinkedModel] = data;
			}

			loadContext.LoadingModelChain.Add(obj.LinkedModel);

			try
			{
				netObj = LoadModelFromRootData(loadContext.Root, data, parent, obj, loadContext);
			}
			finally
			{
				// Remove from loading chain after loading
				loadContext.LoadingModelChain.Remove(obj.LinkedModel);
			}
			skipChildren = true;
		}
		else
		{
			// Name-based reuse belongs only to Polytoria's pre-existing World
			// service singletons. Ordinary Roblox siblings often share names;
			// merging them destroys geometry, joints, scripts, and identity.
			if (existing != null && loadContext.ReusableWorldChildren.Contains(existing)
				&& loadContext.ReusedWorldChildren.Add(existing))
			{
				netObj = existing;
			}
			else
			{
				netObj = Globals.LoadNetworkedObject(className);
			}
		}

		if (netObj == null)
		{
			PT.PrintWarn("[PF] [WARN] Unknown class: ", className);
			netObj = Globals.LoadNetworkedObject("MissingInstance");
		}

		if (netObj == null)
		{
			PT.PrintWarn("[PF] [WARN] netObj is null");
			return null;
		}

		if (isModelRoot && netObj is Instance objRoot)
		{
			loadContext.ModelRoot = objRoot;
		}

		netObj.Root = loadContext.Root;
		netObj.ObjectID = obj.ID;
		netObj.AutoInvokeReady = false;
		// Set to false as properties set will override it.
		netObj.CallInitOverrides = false;
		netObj.TrySetName(loadContext.ShareShortObjectName(obj.Name));

		if (!isModelRoot && netObj is Instance i)
		{
			i.ModelRoot = loadContext.ModelRoot;
		}

		hasParent = netObj.GetParent() != null;

		if (parent != null && !hasParent)
		{
			netObj.SetNetworkParent(parent, force: true);
			hasParent = true;
		}

		if (parent == null)
		{
			// For non instance children to initialize
			netObj.InitEntry();
		}

		loadContext.SpawnedObjects.TryAdd(obj.ID, netObj);

		// Load properties
		LoadProperties(obj, netObj, loadContext);
		// Native names reject characters Roblox permits (for example the
		// Kitchen/Bath product category). Preserve the exact imported identity
		// for Lua indexing and FindFirstChild, as the XML importer already does.
		if (netObj is Instance imported && !string.IsNullOrEmpty(imported.RobloxSourceClass))
			imported.LegacyName = obj.Name;
		ResolvePendingRef(obj.ID, netObj, loadContext);
		profile?.ClassSetup(className, classStarted);

		if (loadContext.InsertChild && !skipChildren)
		{
			// Load child
			foreach (PolyObject child in obj.Children)
			{
				FromPolyObject(child, loadContext, netObj);
			}
		}

		if (isModelRoot)
		{
			loadContext.ModelRoot = null;
		}

		if (hasParent && !isModelRoot)
		{
			long readyStarted = profile != null ? Stopwatch.GetTimestamp() : 0;
			try { netObj.InvokePropReady(); }
			finally
			{
				if (profile != null) { profile.ReadyTicks += Stopwatch.GetTimestamp() - readyStarted; profile.ReadyCalls++; }
			}
		}

		return netObj;
	}

	private static void LoadEditableOverrides(PolyObject obj, Instance rootInstance, PolyLoadContext loadContext, PolyLoadContext globalLoadContext)
	{
		// NOTE: Retrieve via ID doesn't work for some reason
		foreach (PolyObject child in GetDescendants(obj))
		{
			if (rootInstance.FindChild(child.Name) is Instance targetByName)
			{
				// Apply overrides
				LoadProperties(child, targetByName, loadContext);
			}
			else
			{
				PT.PrintWarn($"[PF] [Warn] {child.Name} override doesn't exist");
			}
		}

		loadContext.ModelRoot = null;
		loadContext.InsertChild = true;

		foreach (PolyObject child in obj.Children)
		{
			if (rootInstance.FindChild(child.Name) == null)
			{
				// Add extra children
				FromPolyObject(child, globalLoadContext, rootInstance);
			}
		}
	}

	private static PolyObject[] GetDescendants(PolyObject obj)
	{
		List<PolyObject> descendants = [];
		Stack<PolyObject> pending = new();
		for (int i = obj.Children.Length - 1; i >= 0; i--) pending.Push(obj.Children[i]);
		while (pending.TryPop(out PolyObject? item))
		{
			descendants.Add(item);
			for (int i = item.Children.Length - 1; i >= 0; i--) pending.Push(item.Children[i]);
		}
		return [.. descendants];
	}

	private static int CountPolyObjects(PolyObject root)
	{
		int count = 0;
		Stack<PolyObject> pending = new();
		pending.Push(root);
		while (pending.Count > 0)
		{
			PolyObject item = pending.Pop();
			count++;
			foreach (PolyObject child in item.Children) pending.Push(child);
		}
		return count;
	}

	private static void QueuePendingRef(string objID, NetworkedObject requester, DatamodelMetaProp prop, PolyLoadContext ctx)
	{
		if (!ctx.PendingReferences.TryGetValue(objID, out var list))
		{
			list = [];
			ctx.PendingReferences[objID] = list;
		}

		requester.PendingProps.Add(prop.Name);
		list.Add((requester, prop));
	}

	private static void ResolvePendingRef(string objID, NetworkedObject resolvedObj, PolyLoadContext ctx)
	{
		if (!ctx.PendingReferences.TryGetValue(objID, out var list))
		{
			return;
		}
		WorldLoadProfile? profile = _worldLoadProfile;
		long referenceStarted = profile != null ? Stopwatch.GetTimestamp() : 0;

		foreach (var (requester, property) in list)
		{
			if (requester.IsDeleted) continue;

			try
			{
				property.Set(requester, resolvedObj);
			}
			catch (Exception ex)
			{
				GD.PushError(ex);
			}

			requester.PendingProps.Remove(property.Name);
		}

		ctx.PendingReferences.Remove(objID);
		if (profile != null)
		{
			profile.ReferenceTicks += Stopwatch.GetTimestamp() - referenceStarted;
			profile.ReferenceBindings += list.Count;
		}
	}

	private static void LoadProperties(PolyObject obj, NetworkedObject netObj, PolyLoadContext loadContext)
	{
		if (_worldLoadProfile is { } profile) profile.PropertyValues += obj.Properties.Count;
		Type dataModelType = netObj.GetType();

		Dictionary<string, DatamodelMetaProp> propertyCache = DatamodelMetaRegistry.GetProps(dataModelType);

		foreach (KeyValuePair<string, object?> prop in obj.Properties)
		{
			// Could be deleted mid-way
			if (netObj.IsDeleted) continue;

			string propName = prop.Key;
			object? propVal = prop.Value;

			if (!propertyCache.TryGetValue(propName, out DatamodelMetaProp? property) || !(property.IsEditable || property.HasSaveInclude))
			{
				PT.Print("Unknown property: ", dataModelType.Name, ".", propName);
				continue;
			}

			try
			{
			if (netObj is StringValue stringValue && propName == "Value" && propVal is JsonElement binaryElement
				&& RobloxBinaryString.TryRead(binaryElement, out byte[] bytes))
			{
				stringValue.SetRobloxBinaryValue(bytes);
				continue;
			}
			object? val = null;

			if (property.IsFileLink)
			{
				string? linkedID = (string?)DeserializePropValue(propVal, typeof(string));
				if (linkedID != null)
				{
					if (loadContext.IndexToFile.TryGetValue(linkedID, out string? pathTo))
					{
						// Create new file link
						val = loadContext.Root.Assets.GetFileLinkByPath(pathTo);
					}
					else
					{
						// Get from ID
						val = loadContext.Root.Assets.GetFileLinkByID(linkedID);
					}
				}
			}
			else if (property.IsObjectRef)
			{
				string? objID = (string?)DeserializePropValue(propVal, typeof(string));

				if (objID == null)
				{
					PT.PrintWarn(propName, " doesn't have ID");
					continue;
				}

				if (loadContext.SpawnedObjects.TryGetValue(objID, out NetworkedObject? refObj))
				{
					// Apply property
					val = refObj;
				}
				else
				{
					// Add prop to pending
					QueuePendingRef(objID, netObj, property, loadContext);
					continue;
				}
			}
			else
			{
				val = DeserializePropValue(propVal, property.PropertyType);
			}

			if (loadContext.ForceCordMigration)
			{
				MigrateAxis(propName, ref val);
			}

				property.Set(netObj, val);
			}
			catch (Exception ex)
			{
				// One bounded, actionable error; never a many-frame native stack dump.
				string message = (ex.InnerException ?? ex).Message;
				PT.PrintErr($"World property load failed: {obj.ClassName}.{propName} [{obj.ID}]: {message[..Math.Min(message.Length, 240)]}");
			}
		}
	}

	public static PolyObject? ToPolyObject(NetworkedObject obj, PolyRoot root, bool isLinkedChild = false)
	{
		Dictionary<string, object?> objProps = [];
		Type objType = obj.GetType();

		if (objType.IsDefined(typeof(SaveIgnoreAttribute))) return null;
		if (obj is Instance preI && !preI.Archivable) return null;

		Dictionary<string, DatamodelMetaProp> saveProps = DatamodelMetaRegistry.GetProps(objType);

		foreach (DatamodelMetaProp prop in saveProps.Values)
		{
			if (!(prop.IsEditable || prop.HasSaveInclude)) continue;
			if (prop.IsObsolete) continue;
			if (prop.HasSaveIgnore) continue;
			if (!prop.Property.CanRead) continue;

			object? val = prop.Get(obj);
			if (val == null) continue;

			DefaultValueAttribute? df = prop.Property.GetCustomAttributeCached<DefaultValueAttribute>();
			if (df != null)
			{
				try
				{
					object? convertedDefault = Convert.ChangeType(df.DefaultValue, prop.Property.PropertyType);

					if (Equals(convertedDefault, val))
					{
						// Ignore default values
						continue;
					}
				}
				catch (Exception ex)
				{
					// Failed to change type, continue anyway
					PT.PrintErr(ex);
					continue;
				}
			}

			if (val is FileLinkAsset fl)
			{
				// Special handling of filelinks
				val = fl.LinkedID;
			}
			else if (val is NetworkedObject netObj)
			{
				if (netObj is not Instance)
				{
					// Add non instance
					if (!root.NonInstanceAdded.TryGetValue(netObj.ObjectID, out PolyObject? refObj))
					{
						refObj = ToPolyObject(netObj, root);
						if (refObj != null)
						{
							root.NonInstanceObjects.Add(refObj);
							root.NonInstanceAdded.Add(netObj.ObjectID, refObj);
						}
					}
				}
				val = netObj.ObjectID;
			}

			try
			{
				objProps.Add(prop.Name, SerializePropValue(val));
			}
			catch (Exception ex)
			{
				PT.PrintWarn("error when serialize: ", ex);
			}
		}

		List<PolyObject> childs = [];

		PolyObject pobj = new()
		{
			Name = obj.Name,
			ClassName = obj.ClassName,
			ID = obj.ObjectID,
			Properties = objProps,
			IsLinkedChild = isLinkedChild
		};

		if (obj is Instance instance)
		{
			bool includeChildren = true;
			if (instance.LinkedModel != null)
			{
				// Save linked model
				pobj.LinkedModel = instance.LinkedModel.LinkedID;
				if (isLinkedChild)
				{
					includeChildren = false;
				}
			}
			if (includeChildren)
			{
				foreach (Instance child in instance.GetChildren())
				{
					Type ct = child.GetType();
					if (ct.GetCustomAttributeCached<SaveIgnoreAttribute>() != null) continue;
					if (child.ModelRoot != null && instance.EditableChildren)
					{
						// Save editable children
						PolyObject? cobj = ToPolyObject(child, root, false);
						if (cobj == null) continue;
						cobj.IsLinkedChild = false;
						childs.Add(cobj);
					}
					else if (child.ModelRoot != null && root.FileType == PolyFileType.Model)
					{
						// Save linked children
						PolyObject? cobj = ToPolyObject(child, root, true);
						if (cobj == null) continue;
						cobj.IsLinkedChild = true;
						childs.Add(cobj);
					}
					else if (child.ModelRoot == null)
					{
						// Save children with no model root
						PolyObject? cobj = ToPolyObject(child, root, false);
						if (cobj == null) continue;
						cobj.IsLinkedChild = false;
						childs.Add(cobj);
					}
				}
			}
		}

		pobj.Children = [.. childs];

		return pobj;
	}

	public static PolyRootData SavePlace(World game)
	{
		PolyRoot root = new() { FileType = PolyFileType.World };
		root.Objects.Add(ToPolyObject(game, root)!);

		return root.ToData();
	}

	public static PolyRootData SaveModel(Instance instance)
	{
		if (instance.GetType().IsDefined(typeof(StaticAttribute))) throw new InvalidOperationException("Static class cannot be made as a model");
		PolyRoot root = new() { FileType = PolyFileType.Model };
		root.Objects.Add(ToPolyObject(instance, root)!);

		return root.ToData();
	}

	public static string SavePlaceAsJSON(World game)
	{
		PolyRootData data = SavePlace(game);
		return JsonSerializer.Serialize(data, PolyJSONGenerationContext.Default.PolyRootData);
	}

	public static byte[] SaveCompressedPlaceAsByte(World game)
	{
		return CompressPolyContent(SavePlaceAsJSON(game).ToUtf8Buffer());
	}

	public static byte[] SaveCompressedModelAsByte(Instance instance)
	{
		return CompressPolyContent(SaveModelAsJSON(instance).ToUtf8Buffer());
	}

	public static byte[] CompressPolyContent(byte[] data)
	{
		return ZstdCompressionUtils.Compress(data);
	}

	public static byte[] WriteRootDataBytes(PolyRootData data, bool compressed = true)
	{
		byte[] json = JsonSerializer.SerializeToUtf8Bytes(data, PolyJSONGenerationContext.Default.PolyRootData);
		return compressed ? CompressPolyContent(json) : json;
	}

	public static byte[] DecompressPolyContent(byte[] data)
	{
		return ZstdCompressionUtils.Decompress(data);
	}

	public static string SaveModelAsJSON(Instance instance)
	{
		PolyRootData data = SaveModel(instance);
		return JsonSerializer.Serialize(data, PolyJSONGenerationContext.Default.PolyRootData);
	}

	public static void SaveWorldToFile(World game, string path)
	{
		if (File.Exists(path))
		{
			if (!IsPolyFileCompressed(path))
			{
				string data = SavePlaceAsJSON(game);
				File.WriteAllText(path, data);
				return;
			}
		}
		byte[] compressed = SaveCompressedPlaceAsByte(game);
		File.WriteAllBytes(path, compressed);
	}

	public static void SaveModelToFile(Instance instance, string path)
	{
		if (File.Exists(path))
		{
			if (IsPolyFileCompressed(path))
			{
				byte[] compressed = SaveCompressedModelAsByte(instance);
				File.WriteAllBytes(path, compressed);
				return;
			}
		}
		string data = SaveModelAsJSON(instance);
		File.WriteAllText(path, data);
	}

	public static Instance? LoadModelFromFile(World root, string path, NetworkedObject? parent = null)
	{
		byte[] bytes = File.ReadAllBytes(path);
		return LoadModel(root, bytes, parent);
	}

	public static bool IsPolyFileCompressed(string path)
	{
		using FileStream fs = new(path, FileMode.Open, System.IO.FileAccess.Read);
		int f = fs.ReadByte();

		// Empty file
		if (f == -1)
		{
			// Return compressed by default
			return true;
		}

		byte firstByte = (byte)f;

		// Detect "{"
		if (firstByte == 0x7B)
		{
			return false;
		}
		else
		{
			return true;
		}
	}

	public partial struct PolyObjReference
	{
		public string ID { get; set; }
	}

	public partial class PolyObject
	{
		public string Name { get; set; } = "";
		public string ClassName { get; set; } = "";
		public string ID { get; set; } = "";
		public Dictionary<string, object?> Properties { get; set; } = [];
		public PolyObject[] Children { get; set; } = [];
		public string? LinkedModel { get; set; }
		public bool IsLinkedChild { get; set; }
	}

	public partial class PolyLoadContext
	{
		private HashSet<string>? _sharedNames;

		internal string ShareShortObjectName(string name)
		{
			// Repeated authored names can share the same immutable string.
			// Bound the side table to one load so imports with unique names
			// do not build a second world-sized index.
			if (string.IsNullOrEmpty(name) || name.Length > 96) return name;
			var names = _sharedNames ??= new(StringComparer.Ordinal);
			if (names.TryGetValue(name, out string? shared)) return shared;
			if (names.Count < 4096) names.Add(name);
			return name;
		}

		public PolyRootData RootData;
		public World Root = null!;
		public Dictionary<string, NetworkedObject> SpawnedObjects = [];
		public Dictionary<string, List<(NetworkedObject obj, DatamodelMetaProp prop)>> PendingReferences = [];
		public bool IsRootHint = false;
		public Instance? ModelRoot = null;
		public bool AssignModelRoot = true;
		public bool DoParentCheck = true;
		public HashSet<Instance> ReusableWorldChildren = [];
		public HashSet<Instance> ReusedWorldChildren = [];
		public PolyFileType LoadType = PolyFileType.World;
		public bool InsertChild = true;
		public HashSet<string> LoadingModelChain = [];
		public Dictionary<string, string> IndexToFile = [];
		public Dictionary<string, PolyRootData> LoadedModel = [];
		public bool ForceCordMigration = false;
	}

	public partial class PolyRoot
	{
		public List<PolyObject> Objects = [];
		public List<PolyObject> NonInstanceObjects = [];
		public Dictionary<string, PolyObject> NonInstanceAdded = [];
		public List<KeyValuePair<string, (string objID, string propName)>> PendingReferences = [];
		public PolyFileType FileType;

		public PolyRootData ToData()
		{
			return new()
			{
				Version = Globals.AppVersion,
				FileType = FileType,
				Objects = [.. Objects],
				NonInstanceObjects = [.. NonInstanceObjects]
			};
		}
	}

	public partial struct PolyRootData
	{
		[JsonInclude] public string Version;
		[JsonInclude] public PolyFileType FileType;
		[JsonInclude] public PolyObject[] Objects;
		[JsonInclude] public PolyObject[] NonInstanceObjects;
		[JsonIgnore] public string FolderPath;
	}

	public enum PolyFileType
	{
		World,
		Model
	}

	public static string ConvertClassName(string className)
	{
		if (className == "UIHorizontalLayout")
		{
			className = "UIHLayout";
		}
		else if (className == "UIVerticalLayout")
		{
			className = "UIVLayout";
		}
		else if (className == "Game")
		{
			className = "World";
		}
		else if (className == "PhysicalModel")
		{
			className = "RigidBody";
		}

		return className;
	}

	public static void MigrateAxis(string propName, ref object? val)
	{
		if ((propName == nameof(Dynamic.Position) || propName == nameof(Dynamic.LocalPosition) || propName == nameof(Physical.Velocity)) && val is Vector3 v3)
		{
			val = v3.Flip();
		}
		else if ((propName == nameof(Dynamic.Rotation) || propName == nameof(Dynamic.LocalRotation) || propName == nameof(Physical.AngularVelocity)) && val is Vector3 vrot3)
		{
			val = vrot3.FlipEuler();
		}
		else if ((propName == nameof(UIField.Rotation)) && val is float f)
		{
			val = -f;
		}
		else if ((propName == nameof(UIField.PositionRelative) || propName == nameof(UIField.PivotPoint)) && val is Vector2 v2)
		{
			val = new Vector2(v2.X, 1 - v2.Y);
		}
		else if ((propName == nameof(UIField.PositionOffset)) && val is Vector2 vo2)
		{
			val = new Vector2(vo2.X, -vo2.Y);
		}
	}

	[JsonSourceGenerationOptions(WriteIndented = true, Converters = [
		typeof(Vector2JsonConverter),
		typeof(Vector3JsonConverter),
		typeof(Transform3DJsonConverter),
		typeof(UnitQuaternionUInt64JsonConverter),
		typeof(VariantJsonConverter),
		typeof(ColorJsonConverter),
		typeof(ColorSeriesJsonConverter),
		typeof(NumberSeriesJsonConverter),
		typeof(NumberRangeJsonConverter)
		], NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals)]
	[JsonSerializable(typeof(string))]
	[JsonSerializable(typeof(bool))]
	[JsonSerializable(typeof(byte))]
	[JsonSerializable(typeof(sbyte))]
	[JsonSerializable(typeof(short))]
	[JsonSerializable(typeof(ushort))]
	[JsonSerializable(typeof(int))]
	[JsonSerializable(typeof(uint))]
	[JsonSerializable(typeof(long))]
	[JsonSerializable(typeof(ulong))]
	[JsonSerializable(typeof(float))]
	[JsonSerializable(typeof(double))]
	[JsonSerializable(typeof(decimal))]

	[JsonSerializable(typeof(Vector2))]
	[JsonSerializable(typeof(Vector3))]
	[JsonSerializable(typeof(Quaternion))]
	[JsonSerializable(typeof(Transform3D))]
	[JsonSerializable(typeof(Color))]
	[JsonSerializable(typeof(Variant))]

	[JsonSerializable(typeof(ColorSeries))]
	[JsonSerializable(typeof(NumberSeries))]
	[JsonSerializable(typeof(NumberRange))]
	[JsonSerializable(typeof(RobloxEnumItem))]
	[JsonSerializable(typeof(UIScale))]
	[JsonSerializable(typeof(ShadowLayer))]
	[JsonSerializable(typeof(ShadowLayer[]))]

	[JsonSerializable(typeof(string[]))]
	[JsonSerializable(typeof(byte[]))]
	[JsonSerializable(typeof(JsonElement))]
	[JsonSerializable(typeof(PolyRootData))]
	[JsonSerializable(typeof(PolyObject))]
	[JsonSerializable(typeof(PolyObject[]))]
	[JsonSerializable(typeof(List<PolyObject>))]
	[JsonSerializable(typeof(Dictionary<string, object>))]
	internal partial class PolyJSONGenerationContext : JsonSerializerContext
	{
	}
}
