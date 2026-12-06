// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Humanizer;
using Polytoria.Attributes;
using Polytoria.Datamodel.Data;
using Polytoria.Datamodel.Interfaces;
using Polytoria.Datamodel.Resources;
using Polytoria.Formats;
using Polytoria.Networking;
using Polytoria.Networking.Synchronizers;
using Polytoria.Scripting;
using Polytoria.Shared;
using Polytoria.Utils;
using Polytoria.Utils.DTOs;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using static Polytoria.Datamodel.Services.NetworkService;
using Polytoria.Compatibility.Roblox;

namespace Polytoria.Datamodel;

[Abstract]
[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicProperties | DynamicallyAccessedMemberTypes.NonPublicFields | DynamicallyAccessedMemberTypes.NonPublicMethods)]
public partial class NetworkedObject : IScriptObject
{
	private static long _hannabonPathRevision;
	internal static long HannabonPathRevision => Interlocked.Read(ref _hannabonPathRevision);
	internal static void InvalidateHannabonPaths() => Interlocked.Increment(ref _hannabonPathRevision);
	private const float DefaultUnreliableSyncInterval = 1;
	private string _name = "Instance";
	private int _sequence = 0;
	private World _game = null!;
	private bool _isReplicating = true;
	private bool _isDeleted = false;
	private int _destroyState;

	private bool _processRegistered = false;
	private bool _physicsProcessRegistered = false;

	private static readonly ConditionalWeakTable<Type, PropertyInfo[]> _editablePropertiesCache = [];
	private static readonly ConditionalWeakTable<Type, PropertyInfo[]> _scriptPropertiesCache = [];
	private static readonly bool _profileClones =
		System.Environment.GetEnvironmentVariable("HANNABON_PROFILE_NATIVE_FRAMES") == "1";
	private static readonly ConcurrentDictionary<NetworkedObject, Node> _netObjToProxy = new();
	private static readonly ConcurrentDictionary<Node, NetworkedObject> _proxyToNetObj = new();

	private Dictionary<string, double>? _lastUnreliableSyncTime;
	private NetworkedObject? _networkParent;

	internal bool InvokedEntry = false;
	private HashSet<NetworkedObject>? _nonInstanceChildren;
	private Dictionary<string, long>? _propertySequence;
	internal Dictionary<string, long> PropertySequence => _propertySequence ??= [];

	public NetworkedObject? NetworkParent
	{
		get => _networkParent;
		set
		{
			if (value == _networkParent || value == this) return;
			for (var ancestor = value; ancestor != null; ancestor = ancestor.NetworkParent)
				if (ReferenceEquals(ancestor, this)) throw new InvalidOperationException("Cannot parent an instance to its descendant.");
			bool wasPrivateTerrain = IsDetachedTerrainCopy;
			bool wasPrivateRuntime = IsDetachedRuntimeObject;
            if(this is RobloxTerrainRegion terrainRegion)terrainRegion.ValidateReplicationParent(value);
			if (wasPrivateTerrain && value != null && !value.IsDetachedTerrainCopy && this is Instance graph)
				foreach (var region in graph.GetDescendants().OfType<RobloxTerrainRegion>())
					region.ValidateReplicationParent(value);
			InvalidateHannabonPaths();
			Instance? ancestryInstance = this as Instance;
			Instance? ancestryOldParent = _networkParent as Instance;
			if (_networkParent != null)
			{
				InvokeExitTree();
				_treeExited?.Invoke();
			}
			if (_networkParent != null && this is not Instance)
			{
				_networkParent._nonInstanceChildren?.Remove(this);
			}
			if (_networkParent is Instance preI && this is Instance selfpreI)
			{
				selfpreI.RemoveNameFromParent();
				selfpreI.RemoveLegacyNameFromParent();
				ref var siblings = ref preI.Children;
				int childIdx = 0;
				while (childIdx < siblings.Count && !ReferenceEquals(siblings[childIdx], selfpreI)) childIdx++;
				if (childIdx < siblings.Count) siblings.RemoveAt(childIdx);
				preI.NotifyChildRemoved(selfpreI);
			}

			UnregisterName();
			_networkParent = value;
			RefreshTerrainCopyGraph(wasPrivateRuntime);
			ReenforceName();
			// Set eligibility for all siblings before child-first EnterTree can
			// publish any of their cross-references. The normal parent/create
			// callbacks below refresh existing records. Publish newly exposed
			// subtrees as one chunk first: streaming membership must see sibling
			// endpoints before it filters the first weld's reference fields.
			if (ancestryInstance != null)
				ancestryInstance.RefreshRobloxStoragePolicy();

			if (_networkParent != null && this is not Instance)
			{
				(_networkParent._nonInstanceChildren ??= []).Add(this);
			}

			if (_networkParent != null)
			{
				if (!InvokedEntry)
				{
					InitEntry();
				}
				else
				{
					InvokeEnterTree();
				}

				try
				{
					PostReparent();
				}
				catch (Exception ex)
				{
					PT.PrintErr(ex);
				}

				_treeEntered?.Invoke();
			}

			if (_networkParent is Instance postI && this is Instance selfpostI)
			{
				selfpostI.AddNameToParent();
				selfpostI.AddLegacyNameToParent();
				postI.Children.Add(selfpostI);
				selfpostI.Index = postI.Children.Count - 1;
				postI.NotifyChildAdded(selfpostI);
			}
            if(this is RobloxTerrainRegion&&IsPropReady&&!IsDetachedTerrainCopy)Root?.ReportNetworkObjectEnterTree(this);
			ancestryInstance?.InvokeRobloxAncestryChanged(ancestryOldParent, _networkParent as Instance);
			if(ancestryInstance is Physical materialPart)materialPart.RefreshRobloxMaterialVariant();
			if(ancestryInstance is RobloxMaterialAppearance or RobloxMaterialService
				||ancestryInstance is {Children.Count:>0} materialGraph&&materialGraph.GetDescendants().Any(child=>child is RobloxMaterialAppearance or RobloxMaterialService))
				RobloxMaterialService.Invalidate(Root);
			InvalidateHannabonPaths();
			// Parent=nil retains the Instance for later reuse. It does not pass
			// through EnterTree/BroadcastReplicate or a SyncVar property update,
			// so explicitly mirror this hierarchy mutation to browser viewers.
			if (ancestryInstance != null && Root?.Network != null)
				Root.Network.RecordHannabonBrowserParent(ancestryInstance);
		}
	}

	public string NetworkPath
	{
		get
		{
			NetworkedObject? instance = this;
			List<string> ancestors = [];
			while (instance != null)
			{
				string name = instance.Name;
				if (instance is not Instance)
				{
					name = "+" + name;
				}
				ancestors.Add(name);
				instance = instance.NetworkParent;
			}
			ancestors.Reverse();
			return string.Join('.', ancestors);
		}
	}

	/// <summary>
	/// Godot node linked with this object
	/// </summary>
	internal Node GDNode = null!;

	/// <summary>
	/// Slot node. This is where Godot child will be added to
	/// </summary>
	internal Node SlotNode = null!;

	[Editable, ScriptProperty, SaveIgnore]
	public string Name
	{
		get => _name;
		set
		{
			if (_name == value)
			{
				return;
			}
			InvalidateHannabonPaths();

			string setto = value;

			if (this is not RobloxMaterialService && GetType().IsDefinedCached(typeof(StaticAttribute), false))
				throw new InvalidOperationException($"Cannot set Name on static type '{GetType().Name}'.");
			if (string.IsNullOrWhiteSpace(setto))
				setto = ClassName;
			if (this is Instance preI)
			{
				preI.RemoveNameFromParent();
			}
			UnregisterName();
			_name = EnforceName(setto);
			RegisterName();
			if (this is Instance postI)
			{
				postI.AddNameToParent();
			}
			_renamed?.Invoke();
			OnPropertyChanged();
		}
	}

	/// <summary>
	/// NameOverride, allows for setting name directly without restrictions, name will still be enforced
	/// </summary>
	internal string NameOverride
	{
		set
		{
			InvalidateHannabonPaths();
			if (this is Instance preI)
			{
				preI.RemoveNameFromParent();
			}
			_name = value;
			ReenforceName();
			if (this is Instance postI)
			{
				postI.AddNameToParent();
			}
			_renamed?.Invoke();
			OnPropertyChanged(nameof(Name));
		}
	}

	[ScriptProperty]
	public string ClassName => GetType().Name;

	[ScriptLegacyProperty("ClassName")]
	public string LegacyClassName => RobloxRuntimeCompatibility.GetSourceClass(this);

	private ScriptSharedTable? _shared;

	[ScriptProperty]
	public ScriptSharedTable Shared
	{
		get
		{
			if (Volatile.Read(ref _shared) is { } existing) return existing;
			ScriptSharedTable created = new();
			return Interlocked.CompareExchange(ref _shared, created, null) ?? created;
		}
		private set => Volatile.Write(ref _shared, value);
	}

	[IgnoreCleanup]
	public World Root
	{
		get => _game;
		set
		{
			_game = value;
			if (_game != null && _game.Network != null && _game.Network.IsServer)
			{
				_game.RegisterNewNetworkedObject(this);
			}
		}
	}

	// Runtime-only module contexts must not register another replicated Instance.
	internal void SetRuntimeScriptRoot(World root) => _game = root;

	public event Action? NetPropertiesReady;
	public event Action? Deleted;

	private PTSignal<string>? _propertyChanged;
	private PTSignal? _renamed;
	[ScriptProperty] public PTSignal<string> PropertyChanged => GetOrCreateSignal(ref _propertyChanged);
	[ScriptProperty] public PTSignal Renamed => GetOrCreateSignal(ref _renamed);

	private string _networkedObjectID = "";
	private string _objectID = "";

	[ScriptProperty, CloneIgnore, SaveIgnore]
	public string NetworkedObjectID
	{
		get => _networkedObjectID;
		internal set
		{
			_networkedObjectID = value;
			Root?.RegisterNetworkedObject(this);
		}
	}

	[ScriptProperty, CloneIgnore, SaveIgnore]
	public string ObjectID
	{
		get => _objectID;
		internal set
		{
			_objectID = value;
			Root?.RegisterObject(this);
		}
	}

	private Dictionary<string, object?>? _lastSyncedValues;
	protected bool isInitialized = false;

	public bool IsDeleted
	{
		get => _isDeleted;
		private set
		{
			_isDeleted = value;
		}
	}

	public bool IsProcessRegistered => _processRegistered;
	public bool IsPhysicsProcessRegistered => _physicsProcessRegistered;

	/// <summary>
	/// Set to false if InvokePropReady is called manually (eg. after properties set)
	/// </summary>
	internal bool AutoInvokeReady { get; set; } = true;

	/// <summary>
	/// Set to false if prop ready should not be called on parent set (eg. when cloning)
	/// </summary>
	internal bool AutoInvokeReadyOnParent { get; set; } = true;

	/// <summary>
	/// Set to false if properties will be overrided, (eg. when loading from saves or cloning)
	/// </summary>
	internal bool CallInitOverrides { get; set; } = true;

	internal bool AutoReplicate { get; set; } = true;

	internal bool ChunkBroadcastOverride { get; set; } = false;

	internal bool DeletedAsChild { get; set; } = false;

	internal int AppliedSequence = 0;

	private HashSet<string>? _pendingProps;
	internal HashSet<string> PendingProps => _pendingProps ??= [];

	internal bool IsPropReady { get; set; } = false;

	internal bool ShouldReplicate = true;
	internal bool ShouldReplicateChild => this is not ServerHidden
		&& (this is not Instance storage || !RobloxStoragePolicy.IsServerOnlyContainer(storage.RobloxSourceClass));

	// If local peer id matches, is server (owns everything), or doesn't exist in server (client owns it's local thing)
	protected bool HasAuthority => Root != null && (Root.Network.LocalPeerID == NetworkAuthority || Root.Network.IsServer || !ExistInNetwork);

	/// <summary>
	/// Check if this object is ready in the network
	/// </summary>
	public bool IsNetworkReady
	{
		get
		{
			if (this is Instance i && i.IsInTemporary) return false;
			return IsPropReady;
		}
	}

	[Export, ScriptProperty]
	public bool ExistInNetwork { get; internal set; } = false;

	[ScriptLegacyProperty("ClientSpawned")]
	public bool ClientSpawned => !ExistInNetwork;

	internal int RemoteSenderId = 0;

	[SyncVar(ServerOnly = true)]
	internal int NetworkAuthority { get; set; } = 1; // Generic network authority

	[SyncVar(ServerOnly = true)]
	internal int NetPropAuthority { get; set; } = 1; // Network authority for changing properties


	private Dictionary<string, NetworkedObject>? _uniqueNames;
	internal Dictionary<string, NetworkedObject> UniqueNames => _uniqueNames ??= [];
	private Dictionary<string, int>? _nameCounters;

	private PTSignal? _treeEntered;
	private PTSignal? _treeExited;
	private PTSignal? _destroying;
	[ScriptProperty] public PTSignal TreeEntered => GetOrCreateSignal(ref _treeEntered);
	[ScriptProperty] public PTSignal TreeExited => GetOrCreateSignal(ref _treeExited);

	[ScriptProperty] public PTSignal Destroying => GetOrCreateSignal(ref _destroying);

	protected static TSignal GetOrCreateSignal<TSignal>(ref TSignal? signal, bool ancestry = false) where TSignal : PTSignal, new()
	{
		if (Volatile.Read(ref signal) is { } existing) return existing;
		TSignal created = new() { DefersAncestryChanges = ancestry };
		return Interlocked.CompareExchange(ref signal, created, null) ?? created;
	}

	public NetworkedObject() : this(true) { }
	protected NetworkedObject(bool createNodes)
	{
		RpcDispatchRegistry.WarmType(GetType());

		// Ignore if use node is false
		if (!createNodes || !Globals.UseNodes) return;
		Node n = CreateGDNode();
		OverrideGDNode(n);
	}

	internal void ReenforceName()
	{
		InvalidateHannabonPaths();
		UnregisterName();
		_name = EnforceName(_name);
		RegisterName();
	}

	public bool TrySetName(string value)
	{
		if (GetType().IsDefinedCached(typeof(StaticAttribute), false)
			|| string.IsNullOrWhiteSpace(value))
			return false;

		Name = value;
		return true;
	}

	private string EnforceName(string original)
	{
		original = original.EnforceName();

		// Roblox permits sibling Instances with identical names. Polytoria's
		// native uniqueness rule silently rewrites imported names (for example,
		// CounterBox -> CounterBox2), breaking Roblox scripts that derive keys
		// from Instance.Name. Keep the authored name throughout legacy worlds.
        if (_game?.IsLegacyWorld == true
            || this is Player && Services.NetworkService.IsDuplicateDeviceAdmissionWaiverActive(DateTimeOffset.UtcNow))
			return original;

		if (NetworkParent == null || (this is Instance { IsInTemporary: true }))
			return original;

		Dictionary<string, NetworkedObject> uniqueNames = NetworkParent.UniqueNames;

		// If name is not taken
		if (!uniqueNames.TryGetValue(original, out NetworkedObject? owner) || ReferenceEquals(owner, this))
		{
			return original;
		}

		(string baseName, int startNumber) = GetBaseNameAndNumber(original);

		int lowestAvailable = startNumber > 0 ? startNumber + 1 : 2;
		ref int number = ref lowestAvailable;
		if (startNumber <= 1)
		{
			number = ref CollectionsMarshal.GetValueRefOrAddDefault(NetworkParent._nameCounters ??= [], baseName, out bool exists);
			if (!exists) number = 2;
		}

		while (uniqueNames.ContainsKey($"{baseName}{number}"))
		{
			number++;
		}

		return $"{baseName}{number}";
	}

	private static (string baseName, int number) GetBaseNameAndNumber(string name)
	{
		if (string.IsNullOrEmpty(name)) return (name, 0);

		int i = name.Length - 1;
		while (i >= 0 && char.IsDigit(name[i]))
		{
			i--;
		}

		if (i == name.Length - 1) return (name, 0);

		string baseName = name[..(i + 1)];
		string numberPart = name[(i + 1)..];
		int number = int.TryParse(numberPart, out int result) ? result : 0;

		if (number == int.MaxValue)
		{
			number = 1;
		}

		return (baseName, number);
	}

	private void RegisterName()
	{
		if (NetworkParent == null || string.IsNullOrEmpty(_name)) return;
		if (_game?.IsLegacyWorld == true)
			NetworkParent.UniqueNames.TryAdd(_name, this);
		else
			NetworkParent.UniqueNames[_name] = this;
	}

	private void UnregisterName()
	{
		if (NetworkParent == null || string.IsNullOrEmpty(_name)) return;

		if (NetworkParent.UniqueNames.TryGetValue(_name, out NetworkedObject? currentOwner)
			&& ReferenceEquals(currentOwner, this))
		{
			NetworkParent.UniqueNames.Remove(_name);
			if (_game?.IsLegacyWorld == true && NetworkParent is Instance parent)
			{
				NetworkedObject? nextOwner = parent.Children.FirstOrDefault(child =>
					!ReferenceEquals(child, this) && child.Name == _name);
				if (nextOwner != null)
					NetworkParent.UniqueNames.TryAdd(_name, nextOwner);
			}
			if (NetworkParent._nameCounters is { } counters)
			{
				(string baseName, int number) = GetBaseNameAndNumber(_name);
				if (number >= 2 && counters.GetValueOrDefault(baseName) > number) counters[baseName] = number;
			}
		}
	}

	internal NetworkedObject? GetNetObj(string networkPath)
	{
		if (string.IsNullOrEmpty(networkPath))
		{
			return null;
		}
		string[] pathParts = networkPath.Split('.');
		NetworkedObject current = this;
		int startIndex = 0;

		if (pathParts.Length > 0 && pathParts[0] == current.Name)
		{
			startIndex = 1;
		}

		for (int i = startIndex; i < pathParts.Length; i++)
		{
			if (current is not Instance instance)
			{
				return null;
			}

			string part = pathParts[i];
			NetworkedObject? found;

			if (part.StartsWith('+'))
			{
				// Non-Instance child
				found = instance.FindNonInstanceChild(part[1..]);
			}
			else
			{
				// Regular Instance child
				found = instance.FindChild(part);
			}

			if (found == null)
			{
				return null;
			}
			current = found;
		}
		return current;
	}

	internal T? GetNetObj<T>(string networkPath) where T : NetworkedObject
	{
		return (T?)GetNetObj(networkPath);
	}

	internal string GetPathTo(NetworkedObject target)
	{
		ArgumentNullException.ThrowIfNull(target);

		List<string> pathParts = [];
		NetworkedObject? current = target;

		while (current != null && current != this)
		{
			string name = current.Name;
			if (current is not Instance)
			{
				name = "+" + name;
			}
			pathParts.Add(name);
			current = current.NetworkParent;
		}

		if (current != this)
		{
			throw new InvalidOperationException($"{target.Name} is not a descendant of {Name}");
		}

		pathParts.Reverse();
		return string.Join('.', pathParts);
	}

	public NetworkedObject? FindNonInstanceChild(string name)
	{
		foreach (NetworkedObject child in _nonInstanceChildren ?? [])
		{
			if (child.Name == name)
			{
				return child;
			}
		}

		return null;
	}

	public static NetworkedObject? GetNetObjFromProxy(Node n)
	{
        for(Node? current=n;current!=null;current=current.GetParent())
            if (_proxyToNetObj.TryGetValue(current, out NetworkedObject? nobj)) return nobj;
		return null;
	}

	/// <summary>
	/// Initialize the node, required to be called manually when using Game
	/// </summary>
	public void InitEntry()
	{
		if (InvokedEntry) return;
		InvokedEntry = true;

		// Assign network ID
		if (Root != null && Root.Network != null)
		{
			if (ObjectID == "")
			{
				ObjectID = Guid.NewGuid().ToString();
			}
		}

		if (this is World)
		{
			GDNode?.Name = "GameProxy";
		}
		EnterTreeRecheck();

		if (Globals.UseNodes)
		{
			EnterTree();
			Init();
			InitDefaultValues();

			if (CallInitOverrides)
				InitOverrides();

#if DEBUG
			ValidateProcessRegistration();
#endif

			if (AutoInvokeReady)
			{
				InvokePropReady();
			}
		}

		isInitialized = true;
	}

	private void InvokeDeleted()
	{
		SetProcess(false);
		SetPhysicsProcess(false);

		_nonInstanceChildren?.Clear();
		_pendingProps?.Clear();

		try
		{
			CleanupProperties();
		}
		catch (Exception ex)
		{
			PT.PrintErr(ex);
		}

		try
		{
			PreDelete();
		}
		catch (Exception ex)
		{
			PT.PrintErr("Exception when exiting: ", ex);
		}

		IsDeleted = true;
		Deleted?.Invoke();
		Root?.ReportNetworkObjectExitTree(this);
		Root?.UnregisterNetworkedObject(this);
		Root?.UnregisterObject(this);

		if (_netObjToProxy.Remove(this, out var gdn))
		{
			// Delete Valid Root node only
			if (Node.IsInstanceValid(gdn) && !DeletedAsChild)
			{
				gdn.QueueFree();
				gdn.Dispose();
			}
			_proxyToNetObj.Remove(gdn, out _);
		}
		else if (IsDetachedRuntimeObject && !DeletedAsChild && Node.IsInstanceValid(GDNode))
		{
			GDNode.QueueFree();
		}
	}

	private sealed record DefaultInit(PropertyInfo Property, object? Value);
	private static readonly ConcurrentDictionary<Type, DefaultInit[]> _defaultInitsCache = new();


	private DefaultInit[] GetDefaultInits()
	{
		Type type = GetType();

		return _defaultInitsCache.GetOrAdd(type, static (_, instance) =>
		{
			return [.. instance.GetEditableProperties().Select(prop =>
			{
				DefaultValueAttribute? attr = prop.GetCustomAttribute<DefaultValueAttribute>();
				if (attr == null)
					return null;

				object? val = ValidateValue(attr.DefaultValue, prop.PropertyType);
				return new DefaultInit(prop, val);
			}).Where(x => x != null).Cast<DefaultInit>()];
		}, this);
	}

	private static object? ValidateValue(object? raw, Type targetType)
	{
		if (raw == null)
			return null;

		Type type = Nullable.GetUnderlyingType(targetType) ?? targetType;

		if (type.IsInstanceOfType(raw))
			return raw;

		if (type.IsEnum)
		{
			if (raw is string s)
				return Enum.Parse(type, s);

			return Enum.ToObject(type, raw);
		}

		return Convert.ChangeType(raw, type);
	}

	private static object? GetCopy(object? value)
	{
		return value switch
		{
			Array a => a.Clone(),
			_ => value
		};
	}

	/// <summary>
	/// Init default values (editable properties with DefaultValue attribute)
	/// </summary>
	private void InitDefaultValues()
	{
		foreach (var defaults in GetDefaultInits())
		{
			try
			{
				defaults.Property.SetValue(this, GetCopy(defaults.Value));
			}
			catch (Exception ex)
			{
				PT.PrintErr(ex);
			}
		}
	}

	internal static void DebugPrintLeftovers(bool p = false)
	{
		PT.Print("_netObjToProxy: ", _netObjToProxy.Count);
		PT.Print("_proxyToNetObj: ", _proxyToNetObj.Count);
		if (p)
		{
			foreach (var item in _netObjToProxy)
			{
				try
				{
					PT.Print(item.Key, ": ", item.Value);
				}
				catch { }
			}
		}
	}

	private void CleanupProperties()
	{
		foreach (PropertyInfo propInfo in GetScriptProperties())
		{
			if (propInfo.PropertyType.IsAssignableTo(typeof(PTSignal)))
			{
				// Disconnect all signals
				GetSignalForCleanup(propInfo)?.DisconnectAll();
			}
			else if (propInfo.PropertyType.IsAssignableTo(typeof(NetworkedObject)) || propInfo.PropertyType.IsAssignableTo(typeof(RefCounted)))
			{
				if (propInfo.IsDefined(typeof(IgnoreCleanupAttribute))) continue;
				// Null references to other NetworkedObjects
				try
				{
					propInfo.SetValue(this, null);
				}
				catch { }
			}
		}
	}

	protected virtual PTSignal? GetSignalForCleanup(PropertyInfo property)
	{
		if (property.DeclaringType == typeof(NetworkedObject))
			return property.Name switch
			{
				nameof(PropertyChanged) => _propertyChanged,
				nameof(Renamed) => _renamed,
				nameof(TreeEntered) => _treeEntered,
				nameof(TreeExited) => _treeExited,
				nameof(Destroying) => _destroying,
				_ => (PTSignal?)property.GetValue(this)
			};
		return (PTSignal?)property.GetValue(this);
	}

	private void InvokeEnterTree()
	{
		if (this is Instance i)
		{
			foreach (Instance item in i.GetChildren())
			{
				item.InvokeEnterTree();
			}
		}

		foreach (NetworkedObject item in _nonInstanceChildren ?? [])
		{
			item.InvokeEnterTree();
		}

		try
		{
			EnterTreeRecheck();
			EnterTree();
		}
		catch (Exception ex)
		{
			PT.PrintErr(ex);
		}
	}

	private void InvokeExitTree()
	{
		try
		{
			if (this is Instance i)
			{
				foreach (Instance item in i.GetChildren())
				{
					item.InvokeExitTree();
				}
			}

			foreach (NetworkedObject item in _nonInstanceChildren ?? [])
			{
				item.InvokeExitTree();
			}

			ExitTree();
		}
		catch (Exception ex)
		{
			GD.PushError(ex);
		}
	}

	/// <summary>
	/// Override this function to initialize the godot node, keep in mind this can be called later if node override is called.
	/// </summary>
	public virtual void InitGDNode() { }

	/// <summary>
	/// Override this function to initialize anything else
	/// </summary>
	public virtual void Init() { }

	/// <summary>
	/// Override this function for overriding properties after default value pass
	/// </summary>
	public virtual void InitOverrides() { }

	/// <summary>
	/// Override this function to deinitialize the object
	/// </summary>
	public virtual void PreDelete() { }

	/// <summary>
	/// Calls when object enters the tree, usually by newly inserted into the tree or is reparented
	/// </summary>
	public virtual void EnterTree() { }

	/// <summary>
	/// Calls when object exit the tree, usually by deletion or is reparented
	/// </summary>
	public virtual void ExitTree() { }

	/// <summary>
	/// Process function
	/// </summary>
	/// <param name="delta"></param>
	public virtual void Process(double delta) { }

	/// <summary>
	/// Physics process function
	/// </summary>
	/// <param name="delta"></param>
	public virtual void PhysicsProcess(double delta) { }

	/// <summary>
	/// Calls when this object has been reparented
	/// </summary>
	public virtual void PostReparent() { }

#if CREATOR
	/// <summary>
	/// Calls when this object has been inserted via creator's insert menu
	/// </summary>
	public virtual void CreatorInserted() { }
#endif

	private void EnterTreeRecheck()
	{
		if (IsDeleted) return;

		// Determine should replicatte
		if (IsDetachedRuntimeObject || this is Instance i && i.IsInServerOnlyStorageHierarchy())
		{
			ShouldReplicate = false;
		}
		else
		{
			ShouldReplicate = true;
		}

		if (Root != null && Root.Network != null && IsNetworkReady)
		{
			if (Root.Network.IsServer)
			{
				if (!ChunkBroadcastOverride)
				{
					BroadcastReplicate();
				}
			}
			else
			{
				FlushPendings();
			}
		}

		if (ChunkBroadcastOverride)
		{
			ChunkBroadcastOverride = false;
		}

		if (GDNode != null && NetworkParent != null)
		{
			if (!Node.IsInstanceValid(NetworkParent.SlotNode)) return;
			Node? parent = GDNode.GetParentOrNull<Node>();
			if (parent == null)
			{
				NetworkParent.SlotNode.AddChild(GDNode);
			}
			else if (parent != NetworkParent.SlotNode)
			{
				GDNode.Reparent(NetworkParent.SlotNode);
			}
		}
	}

	/// <summary>
	/// Create GD Node
	/// </summary>
	/// <returns></returns>
	public virtual Node CreateGDNode()
	{
		if (GDNode != null) return GDNode;
		Node? node = Globals.LoadNetworkedObjectScene(ClassName);
		if (node != null)
		{
			return node;
		}
		return new();
	}

	/// <summary>
	/// Emits when properties are ready in network
	/// </summary>
	public virtual void Ready() { }

	internal void InvokePropReady()
	{
		// Flush pending outright (for objects that may exists before, such as SunLight/Camera)
		if (Root != null && Root.Network != null)
		{
			FlushPendings();
		}

		Root?.Network?.ReplicateSync.CountInstanceLoaded(this);

		if (IsPropReady) return;
		IsPropReady = true;

		// Send replication when ready
		if (Root != null)
		{
			if (Root.Network != null)
			{
				if (Root.Network.IsServer && AutoReplicate)
				{
					BroadcastReplicate();
				}
				Root.ReportNetworkObjectEnterTree(this);
			}
		}

		if (this is Instance ie)
		{
			// Invoke for children
			foreach (Instance item in ie.GetChildren())
			{
				item.InvokePropReady();
			}
		}

		NetPropertiesReady?.Invoke();
		Ready();
		Root?.ReportNetworkedObjectReady(this);
	}

	private void FlushPendings()
	{
		Root.Network.ReplicateSync.FlushPendingReplicates(this);
		Root.Network.PropSync.FlushPendingProps(this);
		Root.Network.PropSync.LookForResolvePending(this);

		if (this is Dynamic dyn)
		{
			Root.Network.TransformSync.ApplyPendingTransforms(dyn);
		}
	}

	internal static Node[] GetDescendantsInternal(Node? innerNode = null)
	{
		if (innerNode == null) return [];
		Node scanNode = innerNode;
		List<Node> nodes = [];

		foreach (Node node in scanNode.GetChildren(true))
		{
			nodes.Add(node);

			// Recursively add child instances
			if (node.GetChildCount(true) > 0)
			{
				nodes.AddRange(GetDescendantsInternal(node));
			}
		}

		return [.. nodes];
	}

	internal static Node[] GetNonInstanceDescendants(Node? innerNode = null)
	{
		if (innerNode == null) return [];
		Node scanNode = innerNode;
		List<Node> nodes = [];

		foreach (Node node in scanNode.GetChildren(true))
		{
			if (!node.HasMeta("_n"))
			{
				nodes.Add(node);

				// Recursively add child instances
				if (node.GetChildCount(true) > 0)
				{
					nodes.AddRange(GetDescendantsInternal(node));
				}
			}
		}

		return [.. nodes];
	}

	[ScriptMethod]
	public bool IsA(string className)
	{
		Type? objType = GetType();

		// Walk up the inheritance chain
		while (objType != null)
		{
			if (string.Equals(objType.Name, className, StringComparison.OrdinalIgnoreCase) ||
				string.Equals(objType.FullName, className, StringComparison.OrdinalIgnoreCase))
				return true;

			objType = objType.BaseType;

			if (objType == null || objType == typeof(NetworkedObject))
			{
				break;
			}
		}

		return false;
	}

	[ScriptLegacyMethod("IsA")]
	public bool LegacyIsA(string className)
	{
		return RobloxRuntimeCompatibility.IsA(this, className);
	}

	protected void OnPropertyChanged([CallerMemberName] string propertyName = "", bool syncToNet = true)
	{
		if(this is RobloxMaterialAppearance materialAppearance)
		{materialAppearance.InvalidateDefinition();RobloxMaterialService.AppearanceChanged(materialAppearance,propertyName);}
		else if(this is RobloxMaterialService)RobloxMaterialService.Invalidate(Root);
		if (_propertyChanged is { HasConnections: true } signal)
			signal.InvokeOne(propertyName);
		if (syncToNet)
			SyncPropToClients(propertyName);
	}

	protected void SyncPropToClients(string propertyName)
	{
		// If network has not started yet, return
		if (Root == null || Root.Network == null) return;

		// If root is not ready, return
		if (!Root.IsLoaded) return;

		// If during replication process, return
		if (!_isReplicating) return;

		PropSyncProp? entry = PropSyncRegistry.GetProp(GetType(), propertyName);

		if (entry == null) return;

		object? current = entry.GetValue(this);

		if (!ShouldBroadcastPropChange(propertyName, entry.HasSyncVar, entry.AllowAuthorWrite, entry.ServerOnly, entry.Unreliable, current, out bool broadcastUnreliable))
			return;

		if (Root.Network.IsServer)
			Root.Network.PropSync.BroadcastPropUpdate(this, entry, current, broadcastUnreliable);
		else
			Root.Network.PropSync.BroadcastPropUpdateToServer(this, entry, current, broadcastUnreliable);
	}

	private bool ShouldBroadcastPropChange(string propertyName, bool hasSyncVar, bool allowAuthorWrite, bool serverOnly, bool unreliableFlag,
		object? current, out bool broadcastUnreliable)
	{
		bool shouldBroadcast =
			!hasSyncVar
			|| (!allowAuthorWrite && !serverOnly)
			|| (allowAuthorWrite && NetworkAuthority == Root.Network.LocalPeerID)
			|| (serverOnly && Root.Network.IsServer)
			|| Root.Network.IsServer;

		broadcastUnreliable = unreliableFlag && !Root.Network.IsServer;

		if (!broadcastUnreliable && _lastSyncedValues?.TryGetValue(propertyName, out object? lastValue) == true)
		{
			if ((lastValue == null && current == null) || (lastValue != null && lastValue.Equals(current))) { return false; }
		}

		(_lastSyncedValues ??= [])[propertyName] = current;

		if (!shouldBroadcast) return false;

		if (broadcastUnreliable && !Root.Network.IsServer)
		{
			double currentTime = Time.GetTicksMsec() / 1000.0;

			if (_lastUnreliableSyncTime?.TryGetValue(propertyName, out double lastSyncTime) == true)
			{
				double elapsed = currentTime - lastSyncTime;

				if (elapsed < DefaultUnreliableSyncInterval)
				{
					return false;
				}
			}

			(_lastUnreliableSyncTime ??= [])[propertyName] = currentTime;
		}

		return true;
	}

	/// <summary>
	/// Get sequence of property name
	/// </summary>
	/// <param name="propertyName"></param>
	/// <returns></returns>
	internal long GetSequenceForProp(string propertyName)
	{
		PropertySequence.TryGetValue(propertyName, out long val);
		val += 1;
		PropertySequence[propertyName] = val;

		return val;
	}

	/// <summary>
	/// Compare sequence with the property
	/// </summary>
	/// <param name="propertyName"></param>
	/// <param name="sequence"></param>
	/// <returns></returns>
	internal bool CompareSequenceForProp(string propertyName, long sequence)
	{
		PropertySequence.TryGetValue(propertyName, out long val);

		if (sequence > val)
		{
			PropertySequence[propertyName] = sequence;
			return true;
		}

		return false;
	}

	private void BroadcastReplicate()
	{
        var queuedWorld = Root;
        var queuedNetwork = queuedWorld?.Network;
		// wait one frame so it's ready
		Callable.From(() =>
		{
            if (!ReferenceEquals(Root, queuedWorld) || !ReferenceEquals(Root?.Network, queuedNetwork)) return;
			SendNetReplicate(true);
		}).CallDeferred();
	}

	private void SendNetReplicate(bool isSyncOnce = false)
	{
        var network = Root?.Network;
        // A deferred create can outlive transport teardown, deletion or an
        // AutoReplicate opt-out. Never dereference an uninitialized synchronizer
        // or claim an object was published when no transport could send it.
        if (IsDeleted || !AutoReplicate || network == null || network.IsDeleted
            || network.IsShuttingDown || network.NetInstance == null || !Root!.IsLoaded || !ShouldReplicate) return;
        network.ReplicateSync.SendNetReplicate(this, isSyncOnce);
		ExistInNetwork = true;
	}

	public NetReplicateData GetNetReplicateData() => GetNetReplicateData(false);

	internal NetReplicateData GetNetReplicateData(bool omitTerrainArchive)
	{
		_sequence++;
		return new NetReplicateData
		{
			Name = Name,
			ClassName = ClassName,
			Authority = NetworkAuthority,
			Props = GetNetPropReplicateData(omitTerrainArchive),
			NodePath = NetworkPath,
			ParentNodePath = NetworkParent?.NetworkPath ?? "",
			ParentNodeID = NetworkParent?.NetworkedObjectID ?? "",
			NetworkID = NetworkedObjectID,
			Index = this is Instance i ? i.Index : 0,
			Sequence = _sequence
		};
	}

	internal void RecvReplicate(NetReplicateData data, TransformPayloadDto? initialPose = null)
	{
		string objName = data.Name;
		string className = data.ClassName;
		int authority = data.Authority;
		NetPropReplicateData[] props = data.Props;
		//PT.Print(Root.Network.LocalPeerID, " ", data.nodePath, " on the way");

		NetworkedObject? existingObj = Root.GetNetObjectFromID(data.NetworkID);
		if (existingObj == null)
		{
			var placeholder = this is Instance instance
				? instance.FindChild(objName) : FindNonInstanceChild(objName);
			if (placeholder is { ExistInNetwork: false } && placeholder.ClassName == className)
				existingObj = placeholder;
		}

		if (existingObj != null)
		{
			NetworkedObject netObj = existingObj;

			// Decline any packet with a sequence number older or equal to the latest applied.
			if (data.Sequence <= netObj.AppliedSequence) return;

			netObj.Root = Root;
			netObj.ExistInNetwork = true;
			netObj.AutoInvokeReady = false;
			netObj.NetworkedObjectID = data.NetworkID;
			netObj.AppliedSequence = data.Sequence;
			if (netObj is Instance i)
			{
				i.Index = data.Index;
			}
			netObj.SetNetworkAuthority(authority, false);
			if (netObj.Name != objName) netObj.NameOverride = objName;
			if (!ReferenceEquals(netObj.NetworkParent, this)) netObj.NetworkParent = this;

			ApplyState(netObj);
			return;
		}

		NetworkedObject? netobj = Globals.LoadNetworkedObject(className);

		if (netobj == null)
		{
			PT.Print("Unknown class: " + className);
			return;
		}

		netobj.Root = Root;
		netobj.NameOverride = objName;
		netobj.ExistInNetwork = true;
		netobj.NetworkedObjectID = data.NetworkID;
		netobj.AutoInvokeReady = false;
		netobj.AppliedSequence = data.Sequence;
		if (netobj is Instance i2)
		{
			i2.Index = data.Index;
		}
		netobj.SetNetworkAuthority(authority, false);
		netobj.NetworkParent = this;

		ApplyState(netobj);

		void ApplyState(NetworkedObject target)
		{
			target.ApplyNetProps(props, false);
			if (initialPose != null && target is Dynamic dynamic)
				Root.Network.TransformSync.ApplyNativeAdmissionPose(dynamic, initialPose);
			if (data.IsSyncOnce) target.InvokePropReady();
		}
	}

	public void SetNetworkAuthority(int peerID, bool recursive = true)
	{
		if (NetworkAuthority != peerID && ShouldReplicate && NetworkedObjectID.Length != 0
			&& Root?.Network?.IsServer == true)
		{
			// A transform callback can reparent/replicate this object and advance
			// its sequence. Allocate the authority sequence after that fence.
			Dynamic.FlushTransformUpdates(Root);
			NetworkAuthority = peerID;
			_sequence++;
			Rpc(nameof(NetRecvNetworkAuthority), peerID, _sequence);
		}
		NetworkAuthority = peerID;
		if (recursive)
		{
			foreach (NetworkedObject item in GetNetworkedChildren())
			{
				item.SetNetworkAuthority(peerID, true);
			}
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private void NetRecvNetworkAuthority(int peerID, int sequence)
	{
		if (sequence <= AppliedSequence) return;
		AppliedSequence = sequence;
		SetNetworkAuthority(peerID, false);
	}

	internal NetworkedObject[] GetNetworkDescendants()
	{
		List<NetworkedObject> instances = [];
		if (_nonInstanceChildren != null) instances.AddRange(_nonInstanceChildren);
		if (this is not Instance root) return [.. instances];

		Stack<Instance> pending = [];
		for (int i = root.Children.Count - 1; i >= 0; i--)
			pending.Push(root.Children[i]);

		while (pending.TryPop(out Instance? instance))
		{
			instances.Add(instance);
			if (instance._nonInstanceChildren != null) instances.AddRange(instance._nonInstanceChildren);
			for (int i = instance.Children.Count - 1; i >= 0; i--)
				pending.Push(instance.Children[i]);
		}

		return [.. instances];
	}

	internal NetworkedObject[] GetReplicateDescendants()
	{
		if (!ShouldReplicateChild) return [];
		if (this is not Instance { Children.Count: > 0 } root)
			return _nonInstanceChildren is { Count: > 0 } children ? [.. children] : [];

		List<NetworkedObject> instances = [];
		if (_nonInstanceChildren != null) instances.AddRange(_nonInstanceChildren);

		Stack<Instance> pending = [];
		for (int i = root.Children.Count - 1; i >= 0; i--)
			pending.Push(root.Children[i]);

		while (pending.TryPop(out Instance? instance))
		{
			instances.Add(instance);
			if (!instance.ShouldReplicateChild) continue;
			if (instance._nonInstanceChildren != null) instances.AddRange(instance._nonInstanceChildren);
			for (int i = instance.Children.Count - 1; i >= 0; i--)
				pending.Push(instance.Children[i]);
		}

		return [.. instances];
	}

	internal NetworkedObject[] GetNetworkedChildren()
	{
		List<NetworkedObject> instances = [];

		if (this is Instance i)
		{
			instances.AddRange(i.Children);
		}
		if (_nonInstanceChildren != null) instances.AddRange(_nonInstanceChildren);

		return [.. instances];
	}

	public void NetSendAllPropUpdate(int toPeerId)
	{
		Root.Network.PropSync.NetSendAllPropUpdate(this, toPeerId);
	}

	/// <summary>
	/// Apply network properties after first replication
	/// </summary>
	/// <param name="props"></param>
	/// <param name="isSyncOnce"></param>
	public void ApplyNetProps(NetPropReplicateData[] props, bool isSyncOnce)
	{
		foreach (NetPropReplicateData prop in props)
		{
			try
			{
				RecvPropUpdate(prop.Name, prop.ValueRaw, prop.Sequence);
			}
			catch (Exception ex)
			{
				PT.PrintErr(Name, " ", ex);
			}
		}
		if (isSyncOnce)
		{
			InvokePropReady();
		}
	}

	public NetPropReplicateData[] GetNetPropReplicateData() => GetNetPropReplicateData(false);

	private NetPropReplicateData[] GetNetPropReplicateData(bool omitTerrainArchive)
	{
		Dictionary<string, PropSyncProp> entries = PropSyncRegistry.GetProps(GetType());

		NetPropReplicateData[] replicateData = new NetPropReplicateData[entries.Count];
		int replicateCount = 0;

		foreach (PropSyncProp entry in entries.Values)
		{
			if (omitTerrainArchive && this is RobloxTerrain && entry.Name == nameof(RobloxTerrain.HannabonTerrainVoxels))
				continue;
			object? value = entry.GetValue(this);

			if (value is NetworkedObject nobj)
			{
				value = nobj.GetObjectRef();

				if (value == null)
				{
					continue;
				}
			}

			if (value != null)
			{
				replicateData[replicateCount++] = new NetPropReplicateData
				{
					Name = entry.Name,
					ValueRaw = entry.Serialize(value),
					Sequence = GetSequenceForProp(entry.Name)
				};
			}
		}

		if (replicateCount != replicateData.Length) Array.Resize(ref replicateData, replicateCount);
		return replicateData;
	}

	public NetPropNetworkedObjectRef? GetObjectRef()
	{
		return new()
		{ NetID = NetworkedObjectID };
	}

	internal void RecvPropUpdate(string propName, byte[] propValueRaw, long sequence)
	{
		PropSyncProp? entry = PropSyncRegistry.GetProp(GetType(), propName);

		if (entry == null) return;

		// Check sequence
		if (sequence != -1 && !CompareSequenceForProp(propName, sequence))
		{
			return;
		}

		object? deserialized;
		try
		{
			deserialized = entry.Deserialize(propValueRaw);
		}
		catch (Exception ex)
		{
			PT.PrintErr("Failed to deserialize prop ", propName, " on ", GetType().Name, ": ", ex);
			return;
		}
		ApplyDecodedPropUpdate(entry, propValueRaw, deserialized);
	}

	internal void RecvPropUpdateDecoded(PropSyncProp entry, byte[] propValueRaw, object? deserialized)
	{
		ApplyDecodedPropUpdate(entry, propValueRaw, deserialized);
	}

	private void ApplyDecodedPropUpdate(PropSyncProp entry, byte[] propValueRaw, object? deserialized)
	{

		if (entry.IsObjectRef)
		{
			// A newer accepted reference (including nil) supersedes its old waiter.
			Root.Network.PropSync.CancelPendingRef(this, entry);
			if (propValueRaw.Length == 0)
			{
				SetPropNoReplicate(entry, null);
				return;
			}

			if (deserialized is NetPropNetworkedObjectRef nref && nref.NetID != null)
			{
				if (Root.Network.ReplicateSync.IsRemovedNetworkID(nref.NetID))
				{
					SetPropNoReplicate(entry, null);
					return;
				}
				NetworkedObject? refObj = Root.GetNetObjectFromID(nref.NetID);
				if (refObj == null)
				{
					PendingProps.Add(entry.Name);
					NetPropNetworkedObjectRef newRef = nref;
					newRef.TargetProp = entry;
					Root.Network.PropSync.AddPendingRef(newRef, this);
				}
				else
				{
				Root.Network.PropSync.TrackNativeStreamReference(this,entry,refObj);
					SetPropNoReplicate(entry, refObj);
				}
			}
			return;
		}

		SetPropNoReplicate(entry, deserialized);
	}

	private void SetPropNoReplicate(PropSyncProp prop, object? value)
	{
		bool wasReplicating = _isReplicating;
		_isReplicating = false;
		// Retire the old waiter before callbacks; they may install a newer one.
		PendingProps.Remove(prop.Name);
		try
		{
			(_lastSyncedValues ??= [])[prop.Name] = value;
			prop.SetValue(this, value);
		}
		catch (InvalidOperationException) { }
		catch (Exception ex)
		{
			PT.PrintErr(ex);
		}
		finally { _isReplicating = wasReplicating; }
	}

	internal void ClearPendingNetworkObjectRef(PropSyncProp prop)
	{
		SetPropNoReplicate(prop, null);
	}

	internal void ResolvePendingNetworkObjectRef(PropSyncProp prop, NetworkedObject target)
	{
		Root.Network.PropSync.TrackNativeStreamReference(this,prop,target);
		SetPropNoReplicate(prop, target);
	}

	public T New<T>(NetworkedObject? parent = null) where T : NetworkedObject
	{
		NetworkedObject obj = NewInternal(typeof(T).Name, parent, Root);
		return (T)obj;
	}

	public static NetworkedObject? NewFromScript([ScriptingCaller] Script caller, string className, NetworkedObject? parent = null)
	{
		return NewInternal(className, parent, caller.Root);
	}

	protected static NetworkedObject NewInternal(string className, NetworkedObject? parent = null, World? root = null, string? initialName = null)
	{
		NetworkedObject netObj = Globals.LoadNetworkedObject(className) ?? throw new Exception(className + " doesn't exist");

		if (!netObj.GetType().IsDefinedCached(typeof(InstantiableAttribute), false))
		{
			netObj.Delete();
			throw new Exception(className + " is not Instantiable");
		}

		if (initialName != null) netObj.Name = initialName;
		if (parent != null)
		{
			netObj.Root = parent.Root;
			netObj.SetNetworkParent(parent);
		}
		else if (root != null)
		{
			netObj.Root = root;
			if (netObj is not BaseAsset and not RobloxTerrainRegion)
			{
				netObj.AutoInvokeReady = false;
				netObj.SetNetworkParent(root.TemporaryContainer);
			}
            else if(netObj is RobloxTerrainRegion){netObj.AutoInvokeReady=false;netObj.InitEntry();}
		}

		if (initialName == null) netObj.Name = className;
		return netObj;
	}

	[ScriptMethod]
	public NetworkedObject Clone(NetworkedObject? parent = null)
	{
		return CloneInternal(parent, true);
	}

	internal NetworkedObject CloneInternal(NetworkedObject? parent = null, bool isRoot = false,
		Dictionary<NetworkedObject, NetworkedObject>? cloneMap = null) =>
		CloneInternal(parent, isRoot, cloneMap, respectArchivable: false);

	internal NetworkedObject CloneInternal(NetworkedObject? parent, bool isRoot,
		Dictionary<NetworkedObject, NetworkedObject>? cloneMap, bool respectArchivable) =>
		CloneInternal(parent, isRoot, cloneMap, respectArchivable, null);

	private sealed class ClonePhaseProfile
	{
		public long Create, Copy, Parent, Pose, Ready;
		public static double Milliseconds(long ticks) => (double)ticks * 1000 / System.Diagnostics.Stopwatch.Frequency;
	}

	private NetworkedObject CloneInternal(NetworkedObject? parent, bool isRoot,
		Dictionary<NetworkedObject, NetworkedObject>? cloneMap, bool respectArchivable, ClonePhaseProfile? phases)
	{
		bool ownsCloneMap = cloneMap == null;
		bool profile = ownsCloneMap && _profileClones && Root is { IsLoaded: true };
		long cloneStarted = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		long cloneAllocation = profile ? GC.GetAllocatedBytesForCurrentThread() : 0;
		if (profile) phases = new();
		double remapMilliseconds = 0;
		int referenceGetters = 0;
		long phaseStarted = phases != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		cloneMap ??= new Dictionary<NetworkedObject, NetworkedObject>();
		NetworkedObject clonedRoot = NewInternal(ClassName, null, Root)!;
		cloneMap.Add(this, clonedRoot);
		if (phases != null) phases.Create += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStarted;

		// Disable auto replicate on instances
		// NOTE: This could be reworked so it sends a chunk of networked objects.
		if (clonedRoot is Instance pi)
		{
			pi.AutoReplicate = false;
		}

		if (this is Instance ti)
		{
			foreach (Instance item in ti.GetChildren())
			{
				if (respectArchivable && !item.Archivable) continue;
				item.CloneInternal(clonedRoot, false, cloneMap, respectArchivable, phases);
			}
		}

		// Don't call init overrides, copy properties will overrides
		clonedRoot.CallInitOverrides = false;

		phaseStarted = phases != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
		CopyProperties(this, clonedRoot, cloneMap);
		if(this is Instance savedSource && clonedRoot is Instance savedClone)
			savedClone.SavedSharedModelProperties=savedSource.SavedSharedModelProperties?.DeepClone().AsObject();
		if (phases != null) phases.Copy += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStarted;

		if (ownsCloneMap)
		{
			// Resolve after the entire subtree exists. Weld endpoints and other
			// sibling references must target the clone, including duplicate names.
			// References outside the cloned subtree retain their original target.
			long remapStarted = profile ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			foreach (var pair in cloneMap)
			{
				var properties = DatamodelMetaRegistry.GetCloneProps(pair.Key.GetType()).Remap;
				if (profile) referenceGetters += properties.Length;
				foreach (DatamodelMetaProp prop in properties)
				{
					if (prop.Get(pair.Key) is NetworkedObject referenced && cloneMap.TryGetValue(referenced, out var replacement))
						prop.Set(pair.Value, replacement);
				}
			}
			if (profile) remapMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(remapStarted).TotalMilliseconds;
		}

		// Reassign model root
		if (clonedRoot is Instance i && this is Instance si && si.LinkedModel != null)
		{
			foreach (Instance item in i.GetDescendants())
			{
				item.ModelRoot ??= i;
			}
		}

		bool callReady = false;
		if (parent != null)
		{
			phaseStarted = phases != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			// Override invoke ready, we'll call them later in this function
			clonedRoot.AutoInvokeReadyOnParent = false;
			clonedRoot.SetNetworkParent(parent);
			clonedRoot.Name = Name;
			callReady = true;
			if (phases != null) phases.Parent += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStarted;
		}

		if (this is Dynamic d && clonedRoot is Dynamic nd)
		{
			phaseStarted = phases != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			d.CopyTransformTo(nd, asGlobal: isRoot);
			if (phases != null) phases.Pose += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStarted;
		}

		if (callReady)
		{
			phaseStarted = phases != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
			// All properties are ready
			clonedRoot.InvokePropReady();
			if (phases != null) phases.Ready += System.Diagnostics.Stopwatch.GetTimestamp() - phaseStarted;
		}

		if (profile && cloneMap.Count >= 128)
		{
			double wallMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(cloneStarted).TotalMilliseconds;
			long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - cloneAllocation;
			GD.Print(FormattableString.Invariant($"HANNABON_DIAG native.clone.phase {{\"objects\":{cloneMap.Count},\"referenceGetters\":{referenceGetters},\"remapMs\":{remapMilliseconds},\"wallMs\":{wallMilliseconds},\"allocatedBytes\":{allocatedBytes},\"createMs\":{ClonePhaseProfile.Milliseconds(phases!.Create)},\"copyMs\":{ClonePhaseProfile.Milliseconds(phases.Copy)},\"parentMs\":{ClonePhaseProfile.Milliseconds(phases.Parent)},\"poseMs\":{ClonePhaseProfile.Milliseconds(phases.Pose)},\"readyMs\":{ClonePhaseProfile.Milliseconds(phases.Ready)}}}"));
		}
		return clonedRoot;
	}

	public static void CopyProperties(NetworkedObject from, NetworkedObject to) =>
		CopyProperties(from, to, null);

	private static void CopyProperties(NetworkedObject from, NetworkedObject to,
		Dictionary<NetworkedObject, NetworkedObject>? cloneMap)
	{
		to.Root = from.Root;

		foreach (DatamodelMetaProp prop in DatamodelMetaRegistry.GetCloneProps(from.GetType()).Copy)
		{
			if (prop.Name == nameof(Instance.RobloxRawPropertiesJson) && prop.Property.DeclaringType == typeof(Instance)
				&& from is Instance source && to is Instance target)
			{
				target.CopyRobloxRawPropertiesFrom(source);
				continue;
			}

			try
			{
				object? val = prop.Get(from);

				// Handle assets (ignore filelinks)
				if (val is BaseAsset baseAsset && val is not FileLinkAsset)
				{
					NetworkedObject cloned = baseAsset.Clone();
					prop.Set(to, cloned);
				}
				// Handle referenced child
				else if (val is Instance i && from is Instance fi && i.IsDescendantOf(fi))
				{
					NetworkedObject? newObj = cloneMap == null ? to.GetNetObj(from.GetPathTo(i)) : cloneMap.GetValueOrDefault(i);
					prop.Set(to, newObj);
				}
				// Handle IData copy
				else if (val is IData d)
				{
					prop.Set(to, d.Clone());
				}
				else
				{
					prop.Set(to, val);
				}
			}
			catch (Exception ex)
			{
				GD.PushError(ex);
			}
		}
	}

	public void Rpc(string methodName, params object?[]? args)
	{
		RpcDispatchEntry entry = RpcDispatchRegistry.GetEntry(GetType(), methodName, out int methodId);

		if (Root == null || Root.Network == null || Root.Network.NetInstance == null)
		{
			entry.InvokeLocal(this, args);
			return;
		}

		if (entry.CallLocal)
		{
			entry.InvokeLocal(this, args);
		}

		byte[] msg = BuildRpcPacket(methodId, true, args);

		if (Globals.UseLogRPC)
		{
			PT.Print($"RPC {methodName} ({msg.Length.Bytes().Kilobytes}kb) ({args?.Length ?? 0} args)");
		}

		if (Root.Network.IsServer)
		{
			if (entry.TransferMode == TransferMode.Reliable && entry.TransferChannel == 0)
			{
				Dynamic.FlushTransformUpdates(Root);
				Root.Network.PropSync.BroadcastBatchedProps();
			}
			if (Root.Network.HasNativeInstanceStreams && IsNativeWorkspaceRpcTarget())
			{
				foreach (int peer in Root.Network.NetInstance.PeerIds)
					if (peer!=Root.Network.LocalPeerID&&!Root.Network.IsHannabonBrowserPeer(peer)
						&&Root.Network.NativeInstanceVisible(peer,NetworkedObjectID))
						Root.Network.NetInstance.SendMessage(peer,msg,entry.TransferMode,entry.TransferChannel);
			}
			else Root.Network.NetInstance.BroadcastMessage(msg, entry.TransferMode, entry.TransferChannel);
		}
		else
		{
			Root.Network.NetInstance.SendMessage(1, msg, entry.TransferMode, entry.TransferChannel);
		}
	}

	internal bool IsNativeWorkspaceRpcTarget()
	{
		if (NetworkedObjectID.Length==0 || GetType().IsDefinedCached(typeof(NoSyncAttribute),true)) return false;
		var environment=Root?.Environment;
		for (var parent=NetworkParent;parent!=null;parent=parent.NetworkParent)
			if (ReferenceEquals(parent,environment)) return true;
		return false;
	}

	private string ProcessRpcTarget()
	{
		// If this is marked as no sync, use network path instead. as ID will not be available
		if (GetType().IsDefinedCached(typeof(NoSyncAttribute), true)) return NetworkPath;
		return string.IsNullOrEmpty(NetworkedObjectID) ? NetworkPath : "i:" + NetworkedObjectID;
	}

	public void RpcId(int id, string methodName, params object?[]? args)
	{
		RpcDispatchEntry entry = RpcDispatchRegistry.GetEntry(GetType(), methodName, out int methodId);

		if (Root == null || Root.Network == null || Root.Network.NetInstance == null)
		{
			entry.InvokeLocal(this, args);
			return;
		}

		if (entry.CallLocal && id == Root.Network.LocalPeerID)
		{
			entry.InvokeLocal(this, args);
		}

		if (id == 1 && Root.Network.IsServer) return;
		// Browser replication/removal is already published by its dedicated bridge.
		// A native RPC must never follow it onto the browser-only codec channel.
		if (Root.Network.IsServer && Root.Network.IsHannabonBrowserPeer(id)) return;
		if (Root.Network.IsServer && Root.Network.HasNativeInstanceStream(id) && IsNativeWorkspaceRpcTarget()
			&& !Root.Network.NativeInstanceVisible(id,NetworkedObjectID)) return;

		byte[] msg = BuildRpcPacket(methodId, false, args);

		if (Globals.UseLogRPC)
		{
			PT.Print($"RPCID {id} {methodName} ({msg.Length.Bytes().Kilobytes}kb) ({args?.Length ?? 0} args)");
		}
		if (Root.Network.IsServer && entry.TransferMode == TransferMode.Reliable && entry.TransferChannel == 0)
		{
			Dynamic.FlushTransformUpdates(Root);
			Root.Network.PropSync.BroadcastBatchedProps();
		}
		Root.Network.NetInstance.SendMessage(id, msg, entry.TransferMode, entry.TransferChannel);
	}

	[ScriptMethod]
	public void Destroy(float time = 0f)
	{
		if (!float.IsFinite(time) || time < 0)
			throw new ArgumentOutOfRangeException(nameof(time), "Destruction delay must be finite and non-negative.");
		if (time == 0)
		{
			InternalDestroy(false);
			return;
		}

		ValidateDestroy();
		_ = DestroyAfterDelay(time);
	}

	private async System.Threading.Tasks.Task DestroyAfterDelay(float time)
	{
		try
		{
			await Globals.Singleton.WaitAsync(time);
			InternalDestroy(false);
		}
		catch (Exception error)
		{
			PT.PrintErr("Delayed destruction failed: ", error);
		}
	}

	internal void DeleteNow()
	{
		InternalDestroy(false);
	}

	internal void ForceDelete()
	{
		InternalDestroy(true);
	}

	private void ValidateDestroy()
	{
		if (GetType().IsDefinedCached(typeof(StaticAttribute), false)) throw new InvalidOperationException("Cannot destroy a static class");
		if (GetType().IsDefinedCached(typeof(InternalAttribute), false)) throw new InvalidOperationException("Cannot destroy an internal class");
		if (this is Player) throw new InvalidOperationException("Cannot destroy a player, use Kick instead.");
	}

	internal void InternalDestroy(bool forceDestroy)
	{
		if (!forceDestroy) ValidateDestroy();
		if (IsDeleted || Interlocked.CompareExchange(ref _destroyState, 1, 0) != 0) return;

		try
		{
			_destroying?.Invoke();

			NetworkedObject? parent = NetworkParent;

			if (parent != null && parent is Instance prei)
			{
				prei.NotifyChildDeleting(this);
			}

			// Remove instance siblings from the tail first. NetworkParent detaches each
			// child from its parent's ordered List; deleting from the front would shift
			// the remaining siblings on every iteration and make wide model deletion O(N²).
			// The snapshot also keeps callback-driven hierarchy edits from invalidating traversal.
			NetworkedObject[] children = GetNetworkedChildren();
			// Legacy ChildRemoved observers can inspect the detached instance before
			// Destroy recursively releases its descendants.
			if (!DeletedAsChild && Root?.IsLegacyWorld == true && this is Instance
				&& parent is Instance { HasChildRemovalObservers: true } && ReferenceEquals(NetworkParent, parent))
				NetworkParent = null;
			for (int childIndex = children.Length - 1; childIndex >= 0; childIndex--)
			{
				NetworkedObject item = children[childIndex];
				item.DeletedAsChild = true;
				item.InternalDestroy(forceDestroy);
			}

			InvokeDeleted();
			NetworkParent = null;

			if (parent != null && parent is Instance i)
			{
				i.NotifyChildDeleted(this);
			}

			// Send remove command explicitly to make sure it's in order
            if (Root != null && Root.Network != null && Root.Network.IsServer && !DeletedAsChild
                && !Root.Network.IsShuttingDown && Root.Network.NetInstance != null)
			{
				Root.Network.ReplicateSync.SendNetReplicateRemove(this);
			}
		}
		finally
		{
			// A callback can recursively request deletion. Keep successful deletions
			// permanently claimed; allow retry if cleanup failed before IsDeleted was set.
			if (!IsDeleted) Volatile.Write(ref _destroyState, 0);
		}
	}

	public NetworkedObject? GetParent()
	{
		return NetworkParent;
	}

	internal void SetNetworkParent(NetworkedObject newParent, bool force = false)
	{
		if (this is Instance ri && newParent is Instance pi)
		{
			if (force)
				ri.ParentOverride = pi;
			else
				ri.Parent = pi;
		}
		else
		{
			NetworkParent = newParent;
		}
	}

	internal void OverrideGDNode(Node to)
	{
		// Ignore if use node is false
		if (!Globals.UseNodes) return;
		if (!GodotObject.IsInstanceValid(to) || to.IsQueuedForDeletion())
			throw new ArgumentException("Replacement scene node must be alive and not queued for deletion.", nameof(to));
		if (ReferenceEquals(GDNode, to)) return;

		if (GDNode != null)
		{
			_netObjToProxy.TryRemove(this, out _);
			_proxyToNetObj.TryRemove(GDNode, out _);
			if (GodotObject.IsInstanceValid(GDNode) && !GDNode.IsQueuedForDeletion()) GDNode.QueueFree();
		}
		GDNode = to;
		SlotNode = to;
		_netObjToProxy[this] = to;
		_proxyToNetObj[to] = this;
		InitGDNode();
        RefreshTerrainCopyRetention();
	}

	public void SetProcess(bool enabled)
	{
		if (IsDeleted) return;

		if (_processRegistered == enabled) return;
		_processRegistered = enabled;
		if (!enabled) Globals.GodotProcess -= Process;
		else if (!IsDetachedRuntimeObject) Globals.GodotProcess += Process;
	}

	public void SetPhysicsProcess(bool enabled)
	{
		if (IsDeleted) return;

		if (_physicsProcessRegistered == enabled) return;
		_physicsProcessRegistered = enabled;
		if (!enabled) Globals.GodotPhysicsProcess -= PhysicsProcess;
		else if (!IsDetachedRuntimeObject) Globals.GodotPhysicsProcess += PhysicsProcess;
	}

	protected byte[] BuildRpcPacket(string methodName, params object?[] args)
	{
		return BuildRpcPacket(RpcDispatchRegistry.GetMethodId(GetType(), methodName), false, args);
	}

	private byte[] BuildRpcPacket(int methodId, bool broadcastAll, object?[]? args)
	{
		byte[][] msg = args == null ? [] : new byte[args.Length][];

		for (int i = 0; i < msg.Length; i++)
		{
			msg[i] = NetworkPropSync.SerializePropValue(args![i]);
		}

		InternalNetMsg.InternalNetMsgPayload payload = new()
		{
			BroadcastAll = broadcastAll,
			Target = ProcessRpcTarget(),
			TargetMethod = methodId,
			ByteArrays = msg,
			OriginSender = 0,
		};

#if DEBUG
		if (Globals.UseNetTrace)
		{
			payload.StackTrace = System.Environment.StackTrace;
		}
#endif

		return SerializeUtils.Serialize(payload);
	}

	[ScriptMethod]
	public void Delete(float time = 0f) => Destroy(time);


	[ScriptMetamethod(ScriptObjectMetamethod.ToString)]
	public static string ToString(NetworkedObject? obj)
	{
		if (obj == null) return "<NetworkedObject>";
		return "<" + obj.ClassName + ":" + obj.Name + ">";
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Eq)]
	public static bool MetamethodEquals(object? a, object? b) => a is NetworkedObject netobj && netobj.Equals(b);

	internal IEnumerable<PropertyInfo> GetEditableProperties()
	{
#pragma warning disable IL2070 // Reflection access is already defined
		return _editablePropertiesCache.GetOrAdd(GetType(), static type =>
		[.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy).Where(p => p.IsDefined(typeof(EditableAttribute)))]
		);
#pragma warning restore IL2070 // 'this' argument does not satisfy 'DynamicallyAccessedMembersAttribute' in call to target method. The parameter of method does not have matching annotations.
	}

	internal IEnumerable<PropertyInfo> GetScriptProperties()
	{
#pragma warning disable IL2070 // Reflection access is already defined
		return _scriptPropertiesCache.GetOrAdd(GetType(), static type =>
		[.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy).Where(p => p.IsDefined(typeof(ScriptPropertyAttribute)) || p.IsDefined(typeof(ScriptLegacyPropertyAttribute)))]
		);
#pragma warning restore IL2070 // 'this' argument does not satisfy 'DynamicallyAccessedMembersAttribute' in call to target method. The parameter of method does not have matching annotations.
	}

	public override bool Equals(object? obj) =>
		obj is NetworkedObject netobj &&
		ExistInNetwork == netobj.ExistInNetwork &&
		(ExistInNetwork ? NetworkedObjectID == netobj.NetworkedObjectID : ObjectID == netobj.ObjectID);

	public override int GetHashCode()
	{
		return base.GetHashCode();
	}

#if DEBUG
	private static readonly ConcurrentDictionary<Type, (bool Process, bool Physics)> ProcessDeclarations = new();
	private static readonly ConcurrentDictionary<(Type Type, bool Physics), byte> ReportedProcessRegistrationWarnings = new();

	private void ValidateProcessRegistration()
	{
		if (IsProcessRegistered && IsPhysicsProcessRegistered) return;
		// Scripts register when their Lua state starts.
		if (this is Script) return;
		Type type = GetType();
		var declared = ProcessDeclarations.GetOrAdd(type, static candidate =>
		{
			const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
			return candidate == typeof(NetworkedObject) ? default
				: (candidate.GetMethod(nameof(Process), flags) != null, candidate.GetMethod(nameof(PhysicsProcess), flags) != null);
		});

		// Map import can create thousands of the same type. Keep the warning
		// actionable without making each instance write to the game log.
		if (declared.Process && !IsProcessRegistered && ReportedProcessRegistrationWarnings.TryAdd((type, false), 0))
			PT.PrintWarn($"{ClassName} declares Process() but doesn't call SetProcess(true)");

		if (declared.Physics && !IsPhysicsProcessRegistered && ReportedProcessRegistrationWarnings.TryAdd((type, true), 0))
			PT.PrintWarn($"{ClassName} declares PhysicsProcess() but doesn't call SetPhysicsProcess(true)");
	}
#endif
}
