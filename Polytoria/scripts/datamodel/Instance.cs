// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;

#if CREATOR
using Polytoria.Creator.UI;
#endif
using Polytoria.Datamodel.Resources;
using Polytoria.Formats;
using Polytoria.Scripting;
using Polytoria.Scripting.Luau;
using Polytoria.Networking.Synchronizers;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Threading;
using System.Reflection;
using System.Text;

namespace Polytoria.Datamodel;

[Abstract]
[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
public partial class Instance : NetworkedObject
{
	public Instance() { }
	protected Instance(bool createNodes) : base(createNodes) { }
	[ScriptLegacyMethod("GetActor")]
	public RobloxActor? GetActor()
	{
		for (Instance? ancestor = this; ancestor != null; ancestor = ancestor.Parent)
			if (ancestor is RobloxActor actor) return actor;
		return null;
	}

    internal JsonObject? SavedSharedModelProperties;
	private const float WaitChildWarningSec = 10.0f;

	private string? _legacyName = null;
	private string[] _tags = [];
	private HashSet<string>? _tagLookup;
	private bool _archivable = true;
	private Dictionary<string, Instance>? _legacyChild;
	private bool _isHidden = false;
	private bool _editableChildren;
	private FileLinkAsset? _linkedModel;
	private Instance? _modelRoot;
	private string _robloxSourceClass = "";
	private string _robloxSourcePath = "";
	private string _robloxAdapterFamily = "";
	// Imported JSON is predominantly ASCII. Keep the compact bytes private
	// so clones can share them and the script/editor property remains a string.
	private object? _robloxRawPropertiesJson = "{}";
	private sealed record WaterSourceProperties(object Value);
	private const int MaxCompressedSourcePropertyLength = 4096;
	private sealed record CompressedSourceProperties(byte[] Bytes, int Length)
	{
		internal string Decode() => string.Create(Length, Bytes, static (text, compressed) =>
		{
			Span<byte> ascii = stackalloc byte[text.Length];
			if (!BrotliDecoder.TryDecompress(compressed, ascii, out int size) || size != text.Length)
				throw new InvalidOperationException("Invalid compact source properties.");
			Encoding.ASCII.GetChars(ascii, text);
		});
	}
	protected bool RobloxRawPropertiesContainWater => _robloxRawPropertiesJson is WaterSourceProperties;
	private Dictionary<string, PTSignal>? _robloxPropertySignals;
	private Dictionary<string, PTSignal>? _robloxAttributeSignals;
	private bool _robloxPropertyDispatcherConnected;
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type Type, string Name), string> RobloxChangedNames = new();
	private string _robloxAttributesJson = "{}";
	private static readonly Dictionary<string, string[]> RobloxPropertyAliases = new(StringComparer.OrdinalIgnoreCase)
	{
		["Name"] = ["Name"], ["Parent"] = ["Parent"],
		["Position"] = ["Position", "CFrame", "CoordinateFrame"], ["Rotation"] = ["Rotation", "CFrame", "CoordinateFrame"],
		["BackgroundColor"] = ["BackgroundColor3"], ["BackgroundTransparency"] = ["BackgroundTransparency"],
		["BorderColor"] = ["BorderColor3"], ["BorderWidth"] = ["BorderSizePixel"],
		["TextColor"] = ["TextColor3", "TextTransparency"], ["FontSize"] = ["TextSize"], ["AutoSize"] = ["TextScaled"],
		["PositionOffset"] = ["Position"], ["PositionRelative"] = ["Position"],
		["SizeOffset"] = ["Size"], ["SizeRelative"] = ["Size"], ["PivotPoint"] = ["AnchorPoint"],
	};

	private Dictionary<string, Instance>? _nameToChild;
	internal ChildList Children;

	internal struct ChildList : IReadOnlyList<Instance>
	{
		private static readonly List<Instance> Empty = [];
		private List<Instance>? _items;

		public readonly int Count => _items?.Count ?? 0;
		public readonly Instance this[int index] => (_items ?? Empty)[index];
		public void Add(Instance child) => (_items ??= []).Add(child);
		public void Insert(int index, Instance child) => (_items ??= []).Insert(index, child);
		public readonly bool Contains(Instance child) => _items?.Contains(child) == true;
		public readonly int FindIndex(Predicate<Instance> match) => (_items ?? Empty).FindIndex(match);
		public readonly void RemoveAt(int index) => (_items ?? Empty).RemoveAt(index);
		public readonly void Clear() => _items?.Clear();
		public readonly Instance[] ToArray() => _items?.ToArray() ?? [];
		public readonly List<Instance>.Enumerator GetEnumerator() => (_items ?? Empty).GetEnumerator();
		readonly IEnumerator<Instance> IEnumerable<Instance>.GetEnumerator() => GetEnumerator();
		readonly System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
	}
	internal int Index = 0;

	[ScriptProperty, IgnoreCleanup]
	public Instance? Parent
	{
		get
		{
			if (this is World)
			{
				return null;
			}

			return (Instance?)NetworkParent;
		}
		set
		{
			if (ReferenceEquals(value, this))
				throw new InvalidOperationException("Cannot parent an instance to itself.");
			if (GetType().IsDefinedCached(typeof(StaticAttribute), false))
			{
				throw new InvalidOperationException("Cannot reparent a static class");
			}
			if (ModelRoot != null && value != null)
			{
				if (value != ModelRoot && !value.IsDescendantOf(ModelRoot))
				{
					throw new InvalidOperationException("Child cannot be reparented outside the root model");
				}
			}

			ParentOverride = value;
		}
	}

	/// <summary>
	/// Set parent without checks
	/// </summary>
	internal Instance? ParentOverride
	{
		get
		{
			if (this is World)
			{
				return null;
			}

			return (Instance?)NetworkParent;
		}
		set
		{
			NetworkedObject? oldParent = Parent;

			bool isTemp = false;
			bool chunkOverride = false;

			if (Root != null && value != null)
			{
				Temporary temporary = Root.TemporaryContainer;
				chunkOverride = Root.Network.IsServer && oldParent == temporary && !AutoReplicate;
				isTemp = value == temporary || value.IsDescendantOf(temporary);
			}

			// A move within Temporary never uses the replication or name pass.
			// For live moves retain the pre-move snapshot for reentrant callbacks.
			NetworkedObject[] descendants = isTemp ? [] : GetReplicateDescendants();
			if (!isTemp && chunkOverride && IsInTemporary)
			{
				NetworkReplicateSync.MarkChunkOverride([this, .. descendants]);
			}

			NetworkParent = value;

			// If set parent, invoke ready
			if (!isTemp && Root != null)
			{
				// Broadcast chunk if is replicated from Temporary
				if (chunkOverride)
				{
					// Call on next frame for descendants to finish initialize
					// this is kinda hacky
					Callable.From(() =>
					{
						// The root may have been destroyed, hidden, or reparented before
						// this frame. Re-enumerate living descendants rather than retaining
						// a stale clone's captured nodes across deferred execution.
						if (IsDeleted || !GodotObject.IsInstanceValid(GDNode) || GDNode.IsQueuedForDeletion()
							|| Root?.Network?.ReplicateSync == null || IsInTemporary || !ShouldReplicate) return;
						NetworkedObject[] live = GetReplicateDescendants()
							.Where(item => !item.IsDeleted && GodotObject.IsInstanceValid(item.GDNode)
								&& !item.GDNode.IsQueuedForDeletion() && item.ShouldReplicate).ToArray();
						Root.Network.ReplicateSync.BroadcastChunk([this, .. live]);
					}).CallDeferred();
				}

				// Rerun name enforcement in case of reparenting from temp
				foreach (NetworkedObject item in descendants)
				{
					item.ReenforceName();
				}

				// NOTE: It's kinda verbose having AutoInvokeReadyOnParent too, but AutoInvokeReady solely won't work with instance created with .New()
				if (!IsPropReady && AutoInvokeReadyOnParent)
				{
					InvokePropReady();
				}
				if (Root.Network.IsServer && !IsHidden)
				{
					if (this is RobloxHumanoid humanoid) humanoid.PrepareStandaloneMotor();
					foreach (var child in GetDescendants().OfType<RobloxHumanoid>())
						child.PrepareStandaloneMotor();
				}
			}
		}
	}

	[CloneInclude, ScriptLegacyProperty("Name"), SyncVar]
	public string LegacyName
	{
		get => _legacyName ?? Name;
		set
		{
			RemoveLegacyNameFromParent();

			_legacyName = value;
			NameOverride = _legacyName;

			AddLegacyNameToParent();
		}
	}

	public string LuaPath
	{
		get
		{
			Instance? instance = this;
			List<string> ancestors = [];

			while (instance != null)
			{
				string? staticAlias = instance.GetType().GetCustomAttribute<StaticAttribute>(false)?.Alias;
				if (staticAlias != null)
				{
					ancestors.Add(staticAlias);
					break;
				}
				else
				{
					ancestors.Add(instance.Name);
				}
				instance = instance.Parent;
			}

			ancestors.Reverse();

			StringBuilder builder = new();
			bool first = true;

			foreach (string name in ancestors)
			{
				// can this name be accessed in Lua using dot.notation?
				// e.g. "Part" or "_Part", not "", "0Part", or "Part!"
				bool canAccessWithDot = name.Length != 0 &&
					(char.IsLetter(name[0]) || name[0] == '_') &&
					(name.Length == 1 || name.Skip(1).All(c => char.IsLetterOrDigit(c) || c == '_'));

				if (canAccessWithDot)
				{
					builder.Append(first ? name : '.' + name);
				}
				else
				{
					// convert name to ["bracket notation"]
					// also filter the name similar to Lua's %q format option just in
					// case it's Evil and can't be read by the interpreter

					builder.Capacity += name.Length + 4;
					builder.Append("[\"");

					foreach (char c in name)
					{
						switch (c)
						{
							case '"':
							case '\\':
							case '\n':
								builder.Append('\\');
								goto default;
							case '\r':
								builder.Append("\\r");
								break;
							case '\0':
								builder.Append("\\000");
								break;
							default:
								builder.Append(c);
								break;
						}
					}

					builder.Append("\"]");
				}
				first = false;
			}

			return builder.ToString();
		}
	}

	public bool IsHidden
	{
		get => _isHidden;
		set
		{
			if (_isHidden == value)
			{
				return;
			}

			_isHidden = value;
			InvokeHiddenChanged();
			OnPropertyChanged();
		}
	}

	[CloneInclude]
	public FileLinkAsset? LinkedModel
	{
		get => _linkedModel;
		set
		{
			if (_linkedModel != null && _linkedModel != value)
			{
				_linkedModel.UnlinkFrom(this);
			}
			_linkedModel = value;
			if (_linkedModel != null)
			{
				_linkedModel.LinkTo(this);
#if CREATOR
				Explorer.RefreshLinked(this);
			}
			else
			{
				Explorer.RefreshLinked(this);
#endif
			}
		}
	}

	public Instance? ModelRoot
	{
		get => _modelRoot;
		set
		{
			if (_modelRoot != null && _modelRoot != value)
			{
				_modelRoot.UnregisterModelChild(this);
			}
			_modelRoot = value;
			_modelRoot?.RegisterModelChild(this);
#if CREATOR
			Explorer.RefreshLinked(this);
#endif
		}
	}


	private Dictionary<string, Instance>? _modelChildren;
	public Dictionary<string, Instance> ModelChilds
	{
		get => _modelChildren ??= [];
		set => _modelChildren = value;
	}

	[Editable(IsHidden = true), DefaultValue(false)]
	public bool EditableChildren
	{
		get => _editableChildren;
		set
		{
			_editableChildren = value;
#if CREATOR
			Explorer.RefreshLinked(this);
#endif
		}
	}

	[Editable(IsHidden = true), ScriptProperty]
	public string[] Tags
	{
		get => _tags;
		set
		{
			if (_tags.SequenceEqual(value))
			{
				return;
			}

			string[] oldTags = _tags;
			var oldTagLookup = _tagLookup;
			HashSet<string>? nextTagLookup = value.Length == 0 ? null : new(value, StringComparer.Ordinal);
			_tags = value;
			_tagLookup = nextTagLookup;
			HashSet<string>? notified = null;
			if (_tagAdded is { HasConnections: true } tagAdded)
				foreach (string tag in value)
					if (oldTagLookup?.Contains(tag) != true && (notified ??= new(StringComparer.Ordinal)).Add(tag))
						tagAdded.InvokeOne(tag);

			notified?.Clear();
			if (_tagRemoved is { HasConnections: true } tagRemoved)
				foreach (string tag in oldTags)
					if (nextTagLookup?.Contains(tag) != true && (notified ??= new(StringComparer.Ordinal)).Add(tag))
						tagRemoved.InvokeOne(tag);

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(true)]
	public bool Archivable
	{
		get => _archivable;
		set
		{
			if (_archivable == value)
			{
				return;
			}

			_archivable = value;
			OnPropertyChanged();
		}
	}

	[ScriptLegacyMethod("Clone")]
	public Instance? RobloxClone() => Archivable ? (Instance)CloneInternal(null, true, null, respectArchivable: true) : null;

	public bool IsInTemporary => IsDescendantOfClass<Temporary>();

	private PTSignal<Instance>? _childAdded;
	private PTSignal<Instance>? _childRemoved;
	private PTSignal<Instance>? _childDeleting;
	private PTSignal<Instance>? _childDeleted;
	private PTSignal<string>? _tagAdded;
	private PTSignal<string>? _tagRemoved;
	private PTSignal<Instance, Instance?>? _ancestryChanged;
	private PTSignal<Instance>? _descendantAdded;
	private PTSignal<Instance>? _descendantRemoving;
	private PTSignal<string>? _robloxChanged;
	[ScriptProperty] public PTSignal<Instance> ChildAdded => GetOrCreateSignal(ref _childAdded, ancestry: true);
	[ScriptProperty] public PTSignal<Instance> ChildRemoved => GetOrCreateSignal(ref _childRemoved, ancestry: true);
	[ScriptProperty] public PTSignal<Instance> ChildDeleting => GetOrCreateSignal(ref _childDeleting);
	[ScriptProperty] public PTSignal<Instance> ChildDeleted => GetOrCreateSignal(ref _childDeleted);
	[ScriptProperty] public PTSignal<string> TagAdded => GetOrCreateSignal(ref _tagAdded);
	[ScriptProperty] public PTSignal<string> TagRemoved => GetOrCreateSignal(ref _tagRemoved);
	[ScriptProperty] public PTSignal<Instance, Instance?> AncestryChanged => GetOrCreateSignal(ref _ancestryChanged, ancestry: true);
	[ScriptProperty] public PTSignal<Instance> DescendantAdded => GetOrCreateSignal(ref _descendantAdded, ancestry: true);
	[ScriptProperty] public PTSignal<Instance> DescendantRemoving => GetOrCreateSignal(ref _descendantRemoving, ancestry: true);
	[ScriptLegacyProperty("Changed")]
	public PTSignal<string> RobloxChanged
	{
		get { EnsureRobloxPropertyDispatcher(); return GetOrCreateSignal(ref _robloxChanged); }
	}

	internal void NotifyChildAdded(Instance child) => _childAdded?.InvokeOne(child);
	internal void NotifyChildDeleting(NetworkedObject child) => _childDeleting?.InvokeOne(child);
	internal void NotifyChildDeleted(NetworkedObject child) => _childDeleted?.InvokeOne(child);
	internal bool HasChildRemovalObservers => _childRemoved?.HasConnections == true;

	internal void NotifyChildRemoved(Instance child)
	{
		_legacyChild?.Remove(child.LegacyName);
		_childRemoved?.InvokeOne(child);
	}

	// Every imported object carries its original identity. This keeps ClassName,
	// IsA, Instance.new, and service aliases correct even when a native Polytoria
	// primitive supplies the object's implementation.
	[Editable, ScriptProperty]
	public string RobloxSourceClass
	{
		get => _robloxSourceClass;
		set
		{
			if (string.Equals(_robloxSourceClass, value, StringComparison.Ordinal)) return;
			bool storagePolicyChanged = RobloxStoragePolicy.IsHiddenContainer(_robloxSourceClass)
				|| RobloxStoragePolicy.IsHiddenContainer(value)
				|| RobloxStoragePolicy.IsServerOnlyContainer(_robloxSourceClass)
				|| RobloxStoragePolicy.IsServerOnlyContainer(value);
			_robloxSourceClass = value;
			if (storagePolicyChanged) RefreshRobloxStoragePolicy();
			// Imported objects learn their Roblox identity after native Init(). Give
			// classes whose setup depends on that identity a second, authoritative hook.
			if (this is Seat seat) seat.OnRobloxSourceClassChanged();
			if (this is Part part) part.OnRobloxSourceClassChanged();
			if (this is GUI3D gui3D) gui3D.OnRobloxSourceClassChanged();
			if (this is SpotLight spotLight) spotLight.OnRobloxSourceClassChanged();
			if (this is PointLight pointLight) pointLight.ApplyRange();
			if (this is RobloxLegacyMessage legacyMessage) legacyMessage.OnRobloxSourceClassChanged();
		}
	}
	[Editable, ScriptProperty] public string RobloxSourcePath { get => _robloxSourcePath; set { if (_robloxSourcePath == value) return; InvalidateHannabonPaths(); _robloxSourcePath = value; } }
	[Editable, ScriptProperty] public string RobloxAdapterFamily { get => _robloxAdapterFamily; set => _robloxAdapterFamily = value; }
	[Editable, ScriptProperty]
	public string RobloxRawPropertiesJson
	{
		get
		{
			object? stored = _robloxRawPropertiesJson;
			if (stored is WaterSourceProperties water) stored = water.Value;
			return stored switch
			{
				CompressedSourceProperties compressed => compressed.Decode(),
				byte[] bytes => Encoding.ASCII.GetString(bytes),
				_ => (string)stored!
			};
		}
		set
		{
			object? stored = value is { Length: >= 64 } && Ascii.IsValid(value.AsSpan())
				? StoreAsciiSourceProperties(value) : value;
			_robloxRawPropertiesJson = this is Part && stored != null && Part.ContainsRobloxWaterMaterial(value)
				? new WaterSourceProperties(stored) : stored;
		}
	}

	private static object StoreAsciiSourceProperties(string value)
	{
		// Source metadata stays byte-exact for editors and scripts. Compress only
		// bounded documents with enough savings to justify an additional object.
		if (value.Length is < 512 or > MaxCompressedSourcePropertyLength)
			return Encoding.ASCII.GetBytes(value);
		Span<byte> ascii = stackalloc byte[value.Length];
		Encoding.ASCII.GetBytes(value, ascii);
		Span<byte> compressed = stackalloc byte[value.Length * 3 / 4];
		if (BrotliEncoder.TryCompress(ascii, compressed, out int size, quality: 1, window: 10))
			return new CompressedSourceProperties(compressed[..size].ToArray(), ascii.Length);
		return ascii.ToArray();
	}

	internal void CopyRobloxRawPropertiesFrom(Instance source)
	{
		if (this is Part && source is not Part)
		{
			RobloxRawPropertiesJson = source.RobloxRawPropertiesJson;
			return;
		}
		_robloxRawPropertiesJson = source._robloxRawPropertiesJson;
	}
	[SyncVar(ServerOnly = true), CloneInclude]
	public string RobloxAttributesJson
	{
		get => _robloxAttributesJson;
		internal set
		{
			if (_robloxAttributesJson == value) return;
			List<PTSignal>? changed = null;
			if (_robloxAttributeSignals is { Count: > 0 } attributeSignals)
			{
				var before = JsonNode.Parse(_robloxAttributesJson) as JsonObject;
				var after = JsonNode.Parse(value) as JsonObject;
				foreach (var (name, signal) in attributeSignals)
				{
					if (!JsonNode.DeepEquals(before?[name], after?[name]))
						(changed ??= []).Add(signal);
				}
			}
			_robloxAttributesJson = value;
			OnPropertyChanged();
			if (changed != null)
				foreach (var signal in changed) signal.Invoke();
		}
	}

	[ScriptMethod]
	public object? GetAttribute(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		if (JsonNode.Parse(RobloxAttributesJson) is not JsonObject attributes || attributes[name] is not JsonObject encoded)
			return null;
		return DecodeRobloxAttribute(encoded);
	}

	[ScriptMethod]
	public void SetAttribute(string name, object? value)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		if (name.Length > 100) throw new ArgumentException("Attribute names cannot exceed 100 characters.", nameof(name));
		JsonObject attributes = JsonNode.Parse(RobloxAttributesJson) as JsonObject ?? new JsonObject();
		JsonObject? encoded = value is null ? null : EncodeRobloxAttribute(value);
		if (encoded is not null && attributes[name]?.ToJsonString() == encoded.ToJsonString()) return;
		if (encoded is null && attributes[name] is null) return;
		if (encoded is null) attributes.Remove(name);
		else attributes[name] = encoded;
		string serialized = attributes.ToJsonString();
		if (serialized.Length > 65536) throw new ArgumentException("Instance attributes exceed the 64 KiB limit.", nameof(value));
		RobloxAttributesJson = serialized;
	}

	[ScriptMethod]
	public Dictionary<string, object?> GetAttributes()
	{
		Dictionary<string, object?> result = new(StringComparer.Ordinal);
		if (JsonNode.Parse(RobloxAttributesJson) is not JsonObject attributes) return result;
		foreach ((string name, JsonNode? node) in attributes)
			if (node is JsonObject encoded) result[name] = DecodeRobloxAttribute(encoded);
		return result;
	}

	[ScriptMethod]
	public PTSignal GetAttributeChangedSignal(string name)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		var signals = _robloxAttributeSignals ??= new(StringComparer.Ordinal);
		if (!signals.TryGetValue(name, out PTSignal? signal))
			signals[name] = signal = new PTSignal();
		return signal;
	}

	private static JsonObject EncodeRobloxAttribute(object value) => value switch
	{
		string text => new JsonObject { ["type"] = "string", ["value"] = text },
		bool boolean => new JsonObject { ["type"] = "boolean", ["value"] = boolean },
		byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal
			=> new JsonObject { ["type"] = "number", ["value"] = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture) },
		Vector2 vector => new JsonObject { ["type"] = "Vector2", ["value"] = new JsonArray(vector.X, vector.Y) },
		Vector3 vector => new JsonObject { ["type"] = "Vector3", ["value"] = new JsonArray(vector.X, vector.Y, vector.Z) },
		Color color => new JsonObject { ["type"] = "Color3", ["value"] = new JsonArray(color.R, color.G, color.B, color.A) },
		Transform3D frame => new JsonObject { ["type"] = "CFrame", ["value"] = new JsonArray(
			frame.Basis.X.X, frame.Basis.X.Y, frame.Basis.X.Z,
			frame.Basis.Y.X, frame.Basis.Y.Y, frame.Basis.Y.Z,
			frame.Basis.Z.X, frame.Basis.Z.Y, frame.Basis.Z.Z,
			frame.Origin.X, frame.Origin.Y, frame.Origin.Z) },
		_ => throw new ArgumentException($"Unsupported attribute type: {value.GetType().Name}", nameof(value)),
	};

	private static object? DecodeRobloxAttribute(JsonObject encoded)
	{
		string? type = encoded["type"]?.GetValue<string>();
		JsonNode? value = encoded["value"];
		return type switch
		{
			"string" => value?.GetValue<string>(),
			"boolean" => value?.GetValue<bool>(),
			"number" => value?.GetValue<double>(),
			"Vector2" when value is JsonArray a && a.Count == 2 => new Vector2(a[0]!.GetValue<float>(), a[1]!.GetValue<float>()),
			"Vector3" when value is JsonArray a && a.Count == 3 => new Vector3(a[0]!.GetValue<float>(), a[1]!.GetValue<float>(), a[2]!.GetValue<float>()),
			"Color3" when value is JsonArray a && a.Count == 4 => new Color(a[0]!.GetValue<float>(), a[1]!.GetValue<float>(), a[2]!.GetValue<float>(), a[3]!.GetValue<float>()),
			"CFrame" when value is JsonArray a && a.Count == 12 => new Transform3D(
				new Basis(new Vector3(a[0]!.GetValue<float>(), a[1]!.GetValue<float>(), a[2]!.GetValue<float>()),
					new Vector3(a[3]!.GetValue<float>(), a[4]!.GetValue<float>(), a[5]!.GetValue<float>()),
					new Vector3(a[6]!.GetValue<float>(), a[7]!.GetValue<float>(), a[8]!.GetValue<float>())),
				new Vector3(a[9]!.GetValue<float>(), a[10]!.GetValue<float>(), a[11]!.GetValue<float>())),
			_ => null,
		};
	}

	internal void AddLegacyNameToParent()
	{
		if (_legacyName != null && Parent != null)
		{
			// A rename can create a duplicate earlier than the cached winner.
			// Resolve the first child in current sibling order on the next read.
			Parent._legacyChild?.Remove(_legacyName);
		}
	}

	internal void RemoveLegacyNameFromParent()
	{
		if (_legacyName != null && Parent != null)
		{
			Parent._legacyChild?.Remove(_legacyName);
		}
	}

	internal void AddNameToParent()
	{
		if (Name != null && Parent != null)
		{
			Parent._nameToChild?.Remove(Name);
		}
	}

	internal void RemoveNameFromParent()
	{
		if (Parent != null && Name != null)
		{
			Parent._nameToChild?.Remove(Name);
		}
	}

	[ScriptMethod]
	public Instance[] GetDescendants()
	{
		return Children.Count == 0 ? [] : EnumerateDescendants().ToArray();
	}

	// Search APIs stop at the first match. Building a full descendant snapshot
	// for each search made hot legacy lookups allocate proportional to the world.
	internal IEnumerable<Instance> EnumerateDescendants()
	{
		Stack<Instance> pending = [];
		for (int i = Children.Count - 1; i >= 0; i--)
			pending.Push(Children[i]);

		// Walk iteratively in the same pre-order as the old recursive method.
		// Recursively returning and copying a new descendant array at each level
		// made a deep hierarchy quadratic and could exhaust the call stack.
		while (pending.TryPop(out Instance? instance))
		{
			yield return instance;
			for (int i = instance.Children.Count - 1; i >= 0; i--)
				pending.Push(instance.Children[i]);
		}

	}

	private PTSignal<Player, Instance>? _robloxDialogChoiceSelected;
	[ScriptLegacyProperty("DialogChoiceSelected")]
	public PTSignal<Player, Instance> RobloxDialogChoiceSelected => GetOrCreateSignal(ref _robloxDialogChoiceSelected);
	internal void NotifyRobloxDialogChoiceSelected(Player player, Instance choice)
	{
		if (this is InteractionPrompt { RobloxSourceClass: "Dialog", InUse: true }) return;
		_robloxDialogChoiceSelected?.Invoke(player, choice);
	}

	[ScriptLegacyMethod("MakeJoints")]
	public void RobloxMakeJoints()
	{
		if (Root.Network.IsServer) RobloxSurfaceJointBuilder.MakeJoints(this);
		HashSet<Weld> joints = [];
		AddJointsFor(this, joints);
		foreach (Instance item in GetDescendants()) AddJointsFor(item, joints);
		foreach (Weld joint in joints) joint.RefreshNativeJoint();
	}

	private static void AddJointsFor(Instance item, HashSet<Weld> joints)
	{
		if (item is Weld weld) joints.Add(weld);
		foreach (Weld connected in Weld.GetWeldsFor(item)) joints.Add(connected);
	}

	[ScriptLegacyMethod("BreakJoints")]
	public void RobloxBreakJoints()
	{
		HashSet<Weld> joints = [];
		AddJointsFor(this, joints);
		foreach (Instance item in GetDescendants()) AddJointsFor(item, joints);
		foreach (Weld joint in joints)
			if (joint.IsRobloxBreakableJoint) joint.Break();
	}

	[ScriptMethod]
	public Instance? FindChild(string name)
	{
		ArgumentNullException.ThrowIfNull(name);
        if (this is Players players && players.HasPlayerNamed(name)) return players.LatestPlayerNamed(name);
		if (_nameToChild?.TryGetValue(name, out Instance? instance) == true)
		{
			if (!instance.IsDeleted && ReferenceEquals(instance.Parent, this) && instance.Name == name) return instance;
			_nameToChild.Remove(name);
		}

		Instance? found = null;
		var childrenByName = _nameToChild ??= [];
		// Refill sibling names in one pass after invalidation. Caching only the
		// requested name makes a batch of N distinct lookups scan N siblings N times.
		foreach (Instance child in Children)
		{
			if (child.IsDeleted || !ReferenceEquals(child.Parent, this)) continue;
			childrenByName.TryAdd(child.Name, child);
			if (found == null && child.Name == name) found = child;
		}

		return found;
	}

	public T? FindChild<T>(string name) where T : Instance
	{
        if (this is Players players && players.HasPlayerNamed(name)) return players.LatestPlayerNamed(name) is T latest ? latest : default;
		foreach (Instance child in Children)
		{
			if (child is T typed && !typed.IsDeleted && ReferenceEquals(typed.Parent, this) && typed.Name == name)
			{
				return typed;
			}
		}

		return default;
	}

	[ScriptMethod]
	public Task<Instance?> WaitChild(string name, float? timeoutSec = null) =>
		WaitChildCore(name, timeoutSec, legacy: false);

	private async Task<Instance?> WaitChildCore(string name, double? timeoutSec, bool legacy)
	{
		CancellationToken cancellation = LuauProvider.HostCallCancellation();
		cancellation.ThrowIfCancellationRequested();
		if (IsDeleted) return null;
		Instance? Find() => legacy ? LegacyFindChild(name) : FindChild(name);
		Instance? child = Find();
		if (child != null)
		{
			return child;
		}
		TaskCompletionSource<Instance?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		void OnChildAdded(Instance newChild)
		{
			// Earlier signal listeners may remove or destroy the delivered child.
			// Resolve current membership instead of completing from a stale payload.
			if (!IsDeleted && Find() is Instance available)
			{
				tcs.TrySetResult(available);
			}
		}
		void OnDestroying() => tcs.TrySetResult(null);
		using CancellationTokenSource warningCts = new();
		Task? warningTask = null;
		bool childAddedConnected = false;
		bool destroyingConnected = false;
		try
		{
			using CancellationTokenRegistration cancellationRegistration = cancellation.Register(
				() => tcs.TrySetCanceled(cancellation));
			cancellation.ThrowIfCancellationRequested();

			ChildAdded.Connect(OnChildAdded);
			childAddedConnected = true;
			cancellation.ThrowIfCancellationRequested();
			Destroying.Connect(OnDestroying);
			destroyingConnected = true;
			cancellation.ThrowIfCancellationRequested();

			// Close the gap between the initial lookup and signal subscription. A child
			// added during that interval would otherwise never wake this waiter.
			if (IsDeleted)
				tcs.TrySetResult(null);
			else if (Find() is Instance addedDuringSubscription)
				tcs.TrySetResult(addedDuringSubscription);

			warningTask = Task.Run(async () =>
			{
				try
				{
					await Task.Delay(TimeSpan.FromSeconds(WaitChildWarningSec), warningCts.Token);
					if (!tcs.Task.IsCompleted)
					{
						PT.PrintWarn($"Possible infinite yield: WaitChild has been waiting for '{name}' for more than {WaitChildWarningSec}s.");
					}
				}
				catch (OperationCanceledException) { }
			});

			if (timeoutSec is double seconds && !double.IsPositiveInfinity(seconds))
			{
				using CancellationTokenSource timeoutCts = new();
				Task timeoutTask = DelayChildTimeout(Math.Max(0, seconds), timeoutCts.Token);
				Task completedTask = await Task.WhenAny(tcs.Task, timeoutTask);
				timeoutCts.Cancel();
				try { await timeoutTask; }
				catch (OperationCanceledException) { }
				if (completedTask == timeoutTask && !tcs.Task.IsCompleted)
					return null;
			}
			return await tcs.Task;
		}
		finally
		{
			// Setup itself can fail after only one listener was attached. Attempt every
			// cleanup independently so one throwing Disconnect cannot retain the other.
			List<Exception>? cleanupFailures = null;
			void Cleanup(Action action)
			{
				try { action(); }
				catch (Exception error) { (cleanupFailures ??= []).Add(error); }
			}
			if (childAddedConnected) Cleanup(() => ChildAdded.Disconnect(OnChildAdded));
			if (destroyingConnected) Cleanup(() => Destroying.Disconnect(OnDestroying));
			Cleanup(warningCts.Cancel);
			if (warningTask != null)
			{
				try { await warningTask; }
				catch (Exception error) { (cleanupFailures ??= []).Add(error); }
			}
			if (cleanupFailures is { Count: > 0 })
				throw new AggregateException("WaitChild cleanup failed", cleanupFailures);
		}
	}

	private static async Task DelayChildTimeout(double seconds, CancellationToken token)
	{
		// Keep each platform timer within its supported range. Measure the
		// remaining timeout from a monotonic clock to avoid accumulating drift.
		long start = System.Diagnostics.Stopwatch.GetTimestamp();
		double remaining = seconds;
		while (remaining > 86400)
		{
			await Task.Delay(TimeSpan.FromDays(1), token);
			remaining = seconds - System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalSeconds;
		}
		await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, remaining)), token);
	}

	public async Task<T?> WaitChild<T>(string name, float? timeoutSec = null) where T : Instance
	{
		return (T?)await WaitChild(name, timeoutSec);
	}


	[ScriptLegacyMethod("FindChild")]
	public Instance? LegacyFindChild(string name)
	{
        if (this is Players players && players.HasPlayerNamed(name)) return players.LatestPlayerNamed(name);
		if (this is World world && !string.IsNullOrWhiteSpace(name))
		{
			Instance? service = RobloxRuntimeCompatibility.ResolveService(world, name);
			if (service != null) return service;
		}
		if (_legacyChild is { } cachedChildren && cachedChildren.TryGetValue(name, out Instance? val))
		{
			if (!val.IsDeleted && ReferenceEquals(val.Parent, this) && val.LegacyName == name)
				return val;
			cachedChildren.Remove(name);
		}

		Instance? found = null;
		var childrenByLegacyName = _legacyChild ??= [];
		foreach (Instance item in Children)
		{
			if (item.IsDeleted || !ReferenceEquals(item.Parent, this) || item.LegacyName == null) continue;
			childrenByLegacyName.TryAdd(item.LegacyName, item);
			if (found == null && item.LegacyName == name) found = item;
		}

		return found;
	}

	[ScriptLegacyMethod("FindFirstChild")]
	public Instance? RobloxFindFirstChild(string name, bool recursive = false)
	{
		Instance? child = LegacyFindChild(name);
		if (child != null || !recursive) return child;
		return RobloxFindFirstDescendant(name);
	}

	[ScriptLegacyMethod("FindFirstDescendant")]
	public Instance? RobloxFindFirstDescendant(string name) =>
		EnumerateDescendants().FirstOrDefault(item => string.Equals(item.LegacyName, name, StringComparison.Ordinal));

	[ScriptLegacyMethod("WaitForChild")]
	public Task<Instance?> RobloxWaitForChild(string name, double? timeoutSec = null)
	{
		ValidateRobloxWaitChildTimeout(timeoutSec);
		return WaitChildCore(name, timeoutSec, legacy: true);
	}

	private static void ValidateRobloxWaitChildTimeout(double? timeoutSec)
	{
		if (timeoutSec is double seconds && (double.IsNaN(seconds) || seconds < 0))
			throw new ArgumentOutOfRangeException(nameof(timeoutSec), "WaitForChild timeout must be non-negative");
	}

	// Roblox only yields when the requested child is absent. Preserve that
	// cooperative ordering before the native async bridge installs a yield task.
	internal bool TryGetExistingRobloxWaitChild(string name, double? timeoutSec, out Instance? child)
	{
		ValidateRobloxWaitChildTimeout(timeoutSec);
		LuauProvider.HostCallCancellation().ThrowIfCancellationRequested();
		child = IsDeleted ? null : LegacyFindChild(name);
		return child != null;
	}

	[ScriptLegacyMethod("FindFirstChildOfClass")]
	public Instance? RobloxFindFirstChildOfClass(string className)
	{
		foreach (Instance item in Children)
			if (string.Equals(RobloxRuntimeCompatibility.GetSourceClass(item), className, StringComparison.Ordinal)) return item;
		return null;
	}

	[ScriptLegacyMethod("FindFirstChildWhichIsA")]
	public Instance? RobloxFindFirstChildWhichIsA(string className, bool recursive = false)
	{
		IEnumerable<Instance> candidates = recursive ? EnumerateDescendants() : Children;
		return candidates.FirstOrDefault(item => RobloxRuntimeCompatibility.IsA(item, className));
	}

	[ScriptLegacyMethod("FindFirstAncestor")]
	public Instance? RobloxFindFirstAncestor(string name)
	{
		for (Instance? item = Parent; item != null; item = item.Parent)
			if (string.Equals(item.LegacyName, name, StringComparison.Ordinal)) return item;
		return null;
	}

	[ScriptLegacyMethod("FindFirstAncestorOfClass")]
	public Instance? RobloxFindFirstAncestorOfClass(string className)
	{
		for (Instance? item = Parent; item != null; item = item.Parent)
			if (string.Equals(RobloxRuntimeCompatibility.GetSourceClass(item), className, StringComparison.Ordinal)) return item;
		return null;
	}

	[ScriptLegacyMethod("FindFirstAncestorWhichIsA")]
	public Instance? RobloxFindFirstAncestorWhichIsA(string className)
	{
		for (Instance? item = Parent; item != null; item = item.Parent)
			if (RobloxRuntimeCompatibility.IsA(item, className)) return item;
		return null;
	}

	[ScriptLegacyMethod("GetPropertyChangedSignal")]
	public virtual PTSignal RobloxGetPropertyChangedSignal(string propertyName)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(propertyName);
		EnsureRobloxPropertyDispatcher();
		var signals = _robloxPropertySignals ??= new(StringComparer.OrdinalIgnoreCase);
		if (!signals.TryGetValue(propertyName, out PTSignal? signal))
		{
			signal = new PTSignal();
			signals[propertyName] = signal;
		}
		return signal;
	}

	private void EnsureRobloxPropertyDispatcher()
	{
		if (!_robloxPropertyDispatcherConnected)
		{
			PropertyChanged.Connect(OnRobloxPropertyChanged);
			_robloxPropertyDispatcherConnected = true;
		}
	}

	private void OnRobloxPropertyChanged(string propertyName)
	{
		string canonical = RobloxChangedNames.GetOrAdd((GetType(), propertyName), static key =>
		{
			if (typeof(Team).IsAssignableFrom(key.Type) && key.Name == nameof(Team.Color))
				return "TeamColor";
			var property = key.Type.GetProperty(key.Name);
			var legacy = property == null ? null : System.Attribute.GetCustomAttribute(property, typeof(ScriptLegacyPropertyAttribute)) as ScriptLegacyPropertyAttribute;
			return legacy?.PropertyName ?? (RobloxPropertyAliases.TryGetValue(key.Name, out var names) ? names[0] : key.Name);
		});
		_robloxChanged?.InvokeOne(canonical);
		if (_robloxPropertySignals is not { } signals) return;
		if (signals.TryGetValue(propertyName, out PTSignal? direct)) direct.Invoke();
		if (!string.Equals(canonical, propertyName, StringComparison.OrdinalIgnoreCase)
			&& signals.TryGetValue(canonical, out PTSignal? canonicalSignal)) canonicalSignal.Invoke();
		if (!RobloxPropertyAliases.TryGetValue(propertyName, out string[]? aliases)) return;
		foreach (string alias in aliases)
			if (!string.Equals(alias, propertyName, StringComparison.OrdinalIgnoreCase)
				&& !string.Equals(alias, canonical, StringComparison.OrdinalIgnoreCase) && signals.TryGetValue(alias, out PTSignal? signal))
				signal.Invoke();
	}

	[ScriptLegacyMethod("ClearAllChildren")]
	public void RobloxClearAllChildren()
	{
		Instance[] children = GetChildren();
		for (int index = children.Length - 1; index >= 0; index--)
			children[index].Destroy();
	}

	[ScriptLegacyMethod("GetFullName")]
	public string RobloxScriptGetFullName()
	{
		Stack<string> names = new();
		for (Instance? item = this; item != null && item is not World; item = item.Parent)
			names.Push(item is Environment && item.Parent is World ? "Workspace" : item.LegacyName);
		return names.Count == 0 ? LegacyName : string.Join(".", names);
	}

	public string RobloxGetFullName() => string.IsNullOrWhiteSpace(RobloxSourcePath) ? LuaPath.Replace("world", "game") : RobloxSourcePath;

	[ScriptMethod]
	public Instance? FindChildByClass(string className)
	{
		foreach (Instance child in Children)
		{
			if (child.ClassName == className)
			{
				return child;
			}
		}

		return null;
	}

	[ScriptMethod]
	public Instance? FindChildWithTag(string tag)
	{
		foreach (Instance child in Children)
		{
			if (child.HasTag(tag))
			{
				return child;
			}
		}

		return null;
	}

	[ScriptMethod]
	public Instance? FindDescendant(string path)
	{
		string[] separatedPath = path.Split('.');
		Instance? inst = this;

		foreach (string segment in separatedPath)
		{
			inst = inst.FindChild(segment);
			if (inst == null)
			{
				return null;
			}
		}

		return inst;
	}

	[ScriptMethod]
	public Instance[] GetChildrenWithTag(string tag)
	{
		List<Instance> childs = [];
		foreach (Instance child in Children)
		{
			if (child.HasTag(tag))
			{
				childs.Add(child);
			}
		}

		return [.. childs];
	}

	[ScriptMethod]
	public Instance[] GetDescendantsWithTag(string tag)
	{
		List<Instance> des = [];
		foreach (Instance child in GetDescendants())
		{
			if (child.HasTag(tag))
			{
				des.Add(child);
			}
		}

		return [.. des];
	}

	[ScriptMethod]
	public Instance? FindAncestorByClass(string className)
	{
		Instance? parent = Parent;
		while (parent != null)
		{
			Type? currentType = parent.GetType();
			// Check current type and all base types
			while (currentType != null)
			{
				if (currentType.Name == className)
					return parent;
				currentType = currentType.BaseType;
			}
			parent = parent.Parent;
		}
		return null;
	}

	[ScriptLegacyMethod("FindChildByClass")]
	public Instance? LegacyFindChildByClass(string className)
	{
		foreach (Instance child in GetChildren())
		{
			if (child.ClassName == XmlFormat.ConvertClassName(className))
			{
				return child;
			}
		}

		return null;
	}

	[ScriptMethod]
	public Instance? FindChildByIndex(int index)
	{
		if (index < 0 || index >= Children.Count) return null;
		return Children[index];
	}

	[ScriptMethod]
	public void MoveChild(Instance child, int index)
	{
		InternalMoveChild(child.Name, index);

		// Root may not be available
		if (Root != null && Root.Network != null && Root.Network.IsServer)
		{
			Rpc(nameof(NetMoveChild), child.Name, index);
		}
	}

	[NetRpc(Networking.AuthorityMode.Authority, TransferMode = Networking.TransferMode.Reliable)]
	private void NetMoveChild(string name, int index)
	{
		if (RemoteSenderId != 1) return;
		InternalMoveChild(name, index);
	}

	internal void InternalMoveChild(string childName, int index)
	{
		Instance? child = FindChild(childName);
		if (child == null) return;

		int childIndex = Children.FindIndex(candidate => ReferenceEquals(candidate, child));

		if (childIndex == -1)
		{
			throw new InvalidOperationException("Child is not a child of this instance");
		}

		int targetIndex = Math.Clamp(index, 0, Children.Count - 1);

		if (childIndex == targetIndex)
		{
			return;
		}

		InvalidateHannabonPaths();
		Children.RemoveAt(childIndex);
		Children.Insert(targetIndex, child);
		// FindChild promises the first matching child in current child order.
		// A cached duplicate-name winner becomes stale when siblings are reordered.
		_nameToChild?.Remove(child.Name);
		_legacyChild?.Remove(child.LegacyName);

		for (int i = 0; i < Children.Count; i++)
		{
			Children[i].Index = i;
		}

#if CREATOR
		Explorer.Move(child, index);
#endif
		if (child.GDNode != null)
		{
			GDNode?.MoveChild(child.GDNode, index);
		}

		child.PostIndexMove();
	}

#if CREATOR
	public virtual void CreatorSelected() { }

	public virtual void CreatorDeselected() { }
#endif

	public override void EnterTree()
	{
		IsHidden = IsInHiddenStorageHierarchy();

#if CREATOR
		Explorer.Singleton?.Insert(this);
#endif
		base.EnterTree();
	}

	internal bool IsInServerOnlyStorageHierarchy()
	{
		for (Instance? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
			if (ancestor is ServerHidden || RobloxStoragePolicy.IsServerOnlyContainer(ancestor.RobloxSourceClass)) return true;
		return false;
	}

	private bool IsInHiddenStorageHierarchy()
	{
		for (Instance? ancestor = this; ancestor != null; ancestor = ancestor.Parent)
			if (ancestor is HiddenBase || RobloxStoragePolicy.IsHiddenContainer(ancestor.RobloxSourceClass)) return true;
		return false;
	}

	internal void RefreshRobloxStoragePolicy(bool replicateChanges = true)
	{
		List<Instance>? hidden = null;
		List<NetworkedObject>? exposed = null;
		void Refresh(Instance instance)
		{
			bool wasReplicated = instance.ShouldReplicate;
			instance.ShouldReplicate = !instance.IsDetachedTerrainCopy&&!instance.IsInServerOnlyStorageHierarchy();
			instance.IsHidden = instance.IsInHiddenStorageHierarchy();
			if (!replicateChanges || wasReplicated == instance.ShouldReplicate) return;
			if (wasReplicated) (hidden ??= []).Add(instance);
			else (exposed ??= []).Add(instance);
		}
		Refresh(this);
		foreach (Instance descendant in GetDescendants()) Refresh(descendant);
		// Finish the entire visibility pass before serializing a weld/reference.
		// EnterTree runs children first, so updating flags while broadcasting can
		// otherwise encode a still-private sibling endpoint as nil permanently.
		if (!replicateChanges || Root?.IsLoaded != true) return;
		if (hidden != null)
			foreach (Instance instance in hidden) Root.Network?.RecordHannabonBrowserRemove(instance);
		if (exposed != null) Root.Network?.RecordHannabonBrowserChunk(exposed);
	}

	public override void Init()
	{
		base.Init();
#if CREATOR
		Renamed.Connect(OnRenamed);
#endif
	}

#if CREATOR
	private void OnRenamed()
	{
		Explorer.Rename(this);
	}
#endif

	public override void PostReparent()
	{
		base.PostReparent();
#if CREATOR
		if (Parent != null)
		{
			Explorer.Reparent(this, Parent);
		}
#endif
	}

	/// <summary>
	/// Fires when this object's index has been moved
	/// </summary>
	public virtual void PostIndexMove() { }

	[ScriptMethod]
	public Instance[] GetChildren()
	{
		return Children.ToArray();
	}

	// Historical Roblox exposed the lowercase children() alias in addition to
	// GetChildren(). Old worlds still call it extensively.
	[ScriptLegacyMethod("children")]
	public Instance[] RobloxChildren() => GetChildren();

	[ScriptMethod]
	public Instance[] GetChildrenOfClass(string className)
	{
		List<Instance> instances = [];

		foreach (Instance item in Children)
		{
			if (item.ClassName == className)
			{
				instances.Add(item);
			}
		}

		return [.. instances];
	}

	[ScriptLegacyMethod("GetChildrenOfClass")]
	public Instance[] LegacyGetChildrenOfClass(string className)
	{
		return GetChildrenOfClass(XmlFormat.ConvertClassName(className));
	}

	public T[] GetChildrenOfClass<T>() where T : Instance
	{
		List<T> instances = [];
		foreach (Instance item in Children)
		{
			if (item is T typedItem)
			{
				instances.Add(typedItem);
			}
		}
		return [.. instances];
	}

	public override void Ready()
	{
		foreach (Instance n in GetChildren())
		{
			(_legacyChild ??= []).TryAdd(n.LegacyName, n);
		}

		base.Ready();
	}

	public override void PreDelete()
	{
		if (_robloxPropertyDispatcherConnected)
		{
			PropertyChanged.Disconnect(OnRobloxPropertyChanged);
			_robloxPropertyDispatcherConnected = false;
		}
		// Detach ownership before releasing callbacks: retained signal references
		// must not keep invoking deleted instances or retaining their script VM.
		DisconnectRobloxSignals(_robloxPropertySignals);
		DisconnectRobloxSignals(_robloxAttributeSignals);
		base.PreDelete();
		ModelRoot?.UnregisterModelChild(this);
		InvalidateHannabonPaths();
		Children.Clear();
#if CREATOR
		Renamed.Disconnect(OnRenamed);
		Explorer.Remove(this);
		Root?.CreatorContext?.Selections.Deselect(this);
#endif
	}

	private static void DisconnectRobloxSignals(Dictionary<string, PTSignal>? signals)
	{
		if (signals == null) return;
		PTSignal[] snapshot = signals.Values.ToArray();
		signals.Clear();
		foreach (PTSignal signal in snapshot) signal.DisconnectAll();
	}

	protected override PTSignal? GetSignalForCleanup(PropertyInfo property)
	{
		if (property.DeclaringType == typeof(Instance))
			return property.Name switch
			{
				nameof(ChildAdded) => _childAdded,
				nameof(ChildRemoved) => _childRemoved,
				nameof(ChildDeleting) => _childDeleting,
				nameof(ChildDeleted) => _childDeleted,
				nameof(TagAdded) => _tagAdded,
				nameof(TagRemoved) => _tagRemoved,
				nameof(AncestryChanged) => _ancestryChanged,
				nameof(DescendantAdded) => _descendantAdded,
				nameof(DescendantRemoving) => _descendantRemoving,
				nameof(RobloxChanged) => _robloxChanged,
				nameof(RobloxDialogChoiceSelected) => _robloxDialogChoiceSelected,
				_ => base.GetSignalForCleanup(property)
			};
		return base.GetSignalForCleanup(property);
	}

	[ScriptMethod]
	public bool IsAncestorOf(Instance instance)
	{
		Instance? parent = instance.Parent;
		while (parent != null)
		{
			if (parent == this)
				return true;
			parent = parent.Parent;
		}
		return false;
	}

	[ScriptMethod]
	public bool IsDescendantOf(Instance instance)
	{
		Instance? parent = Parent;
		while (parent != null)
		{
			if (parent == instance)
				return true;
			parent = parent.Parent;
		}
		return false;
	}

	[ScriptMethod]
	public bool IsDescendantOfClass(string className)
	{
		Instance? parent = Parent;

		while (parent != null)
		{
			Type? currentType = parent.GetType();
			while (currentType != null && currentType != typeof(object))
			{
				if (currentType.Name == className)
					return true;
				if (currentType == typeof(NetworkedObject))
					break;
				currentType = currentType.BaseType;
			}
			parent = parent.Parent;
		}
		return false;
	}

	public bool IsDescendantOfClass<T>()
	{
		Instance? parent = Parent;
		while (parent != null)
		{
			if (parent is T)
				return true;
			parent = parent.Parent;
		}
		return false;
	}

	[ScriptMethod("New")]
	public static Instance? ScriptNew([ScriptingCaller] Script caller, string className, Instance? parent = null)
	{
		return NewStatic(className, parent, caller.Root);
	}

	public Instance? New(string className, Instance? parent = null)
	{
		return NewStatic(className, parent, Root);
	}

	public static Instance? NewStatic(string className, Instance? parent = null, World? root = null)
	{
		return NewInstance(className, parent, root, null);
	}

	private static Instance? NewInstance(string className, Instance? parent, World? root, string? initialName)
	{
		NetworkedObject obj = NewInternal(className, parent, root, initialName);
		if (obj is not Instance)
		{
			obj.Destroy();
			return null;
		}
		return (Instance)obj;
	}

	[ScriptLegacyMethod("New")]
	public static Instance? LegacyNew([ScriptingCaller] Script caller, string className, Instance? parent = null)
	{
		string target = RobloxRuntimeCompatibility.ResolveClassTarget(className);
		Instance? i = NewInstance(target, parent, caller.Root, className);
		if (i != null)
		{
			i.RobloxSourceClass = className;
			i.RobloxSourcePath = className;
			i.RobloxAdapterFamily = "RuntimeInstanceNew";
			ApplyLegacyGuiLayoutDefaults(i);
			// Native Polytoria rigid bodies default to anchored for editor safety.
			// Roblox-created BaseParts default to unanchored, so apply that API
			// default at construction time before scripts set velocity or forces.
			// SpawnLocation is the Roblox BasePart subtype whose inserted default
			// remains anchored.
			if (i is Physical physical && RobloxRuntimeCompatibility.IsA(i, "BasePart")
				&& !className.Equals("SpawnLocation", StringComparison.OrdinalIgnoreCase))
				physical.Anchored = false;
			if (i is RobloxMeshModifier modifier)
			{
				if (className == "BlockMesh") modifier.MeshType = 6;
				else if (className == "CylinderMesh") modifier.MeshType = 4;
			}
			if (className == "ProximityPrompt" && i is InteractionPrompt prompt)
			{
				prompt.HoldDuration = 0;
				prompt.ObjectText = "";
				prompt.RequireFacing = false;
			}
			return i;
		}
		return null;
	}

	private static void ApplyLegacyGuiLayoutDefaults(Instance instance)
	{
		// Native UI controls insert around their center. Roblox Instance.new
		// GuiObjects start at the parent's top-left with a top-left anchor.
		// Keep native/editor and persisted GUI layout unchanged; layer collectors
		// (SurfaceGui, BillboardGui, ScreenGui) do not inherit GuiObject.
		if (instance is not UIField gui || !RobloxRuntimeCompatibility.IsA(instance, "GuiObject")) return;
		gui.PositionRelative = Vector2.Zero;
		gui.PositionOffset = Vector2.Zero;
		gui.SizeRelative = Vector2.Zero;
		gui.SizeOffset = new Vector2(100, 100);
		gui.PivotPoint = Vector2.Zero;
		// Apply content presets only to the matching Roblox source class.
		// Native controls and ImageButton's inherited label retain their defaults.
		if (instance is UILabel label && instance.RobloxSourceClass is "TextLabel" or "TextButton")
			label.Text = instance.RobloxSourceClass == "TextButton" ? "Button" : "Label";
		else if (instance is UITextInput input)
			input.Text = "TextBox";
		if (instance is UIScrollView scrolling)
			scrolling.RobloxCanvasSizeRelative = new Vector2(0, 2);
		// Passive Roblox Frames and labels must not inherit native UIField's
		// active default: the browser honors that replicated flag as an input
		// sink, which would mark otherwise valid weapon clicks as processed.
		gui.RobloxActive = RobloxRuntimeCompatibility.IsA(instance, "GuiButton");
	}

	// Remove predates Destroy. In particular, classic HopperBin scripts reuse
	// unparented body movers after releasing and pressing the mouse again.
	[ScriptLegacyMethod("Remove")]
	public void RobloxRemove()
	{
		Instance[] descendants = GetDescendants();
		Instance[] removed = new Instance[descendants.Length + 1];
		removed[0] = this;
		Array.Copy(descendants, 0, removed, 1, descendants.Length);
		foreach (Instance item in removed) item.Parent = null;
	}

	public Instance? GetModelChildFromID(string objID)
	{
		ArgumentNullException.ThrowIfNull(objID);
		return _modelChildren?.TryGetValue(objID, out Instance? instance) == true ? instance : null;
	}

#if CREATOR
	public void SaveModel()
	{
		if (LinkedModel == null) return;
		Root.LinkedSession.SaveModel(this, LinkedModel.LinkedPath!);
	}

	public void DetachModel()
	{
		LinkedModel = null;

		foreach (Instance item in GetDescendants())
		{
			if (item.ModelRoot == this)
			{
				item.ModelRoot = null;
			}
		}
	}
#endif

	public void RegisterModelChild(Instance i)
	{
		ModelChilds.Add(i.ObjectID, i);
	}

	public void UnregisterModelChild(Instance i)
	{
		_modelChildren?.Remove(i.ObjectID);
	}

	[ScriptMethod]
	public void AddTag(string tag)
	{
		if (string.IsNullOrEmpty(tag) || _tagLookup?.Contains(tag) == true)
			return;

		Tags = [.. Tags, tag];
		// Notified in Tags setter
	}

	[ScriptMethod]
	public void RemoveTag(string tag)
	{
		if (string.IsNullOrEmpty(tag) || _tagLookup?.Contains(tag) != true)
			return;

		int retainedCount = 0;
		foreach (string existing in Tags)
			if (existing != tag) retainedCount++;
		string[] retained = new string[retainedCount];
		int index = 0;
		foreach (string existing in Tags)
			if (existing != tag) retained[index++] = existing;
		Tags = retained;
		// Notified in Tags setter
	}

	[ScriptLegacyMethod("GetTags")]
	public string[] RobloxGetTags() => [.. Tags];

	[ScriptMethod]
	public bool HasTag(string tag)
	{
		return _tagLookup?.Contains(tag) == true;
	}

	private void InvokeHiddenChanged()
	{
		// Put in callable so when reparented to another hidden it doesn't stack
		bool myVal = _isHidden;
		Callable.From(() =>
		{
			if (_isHidden != myVal) return;
			if (IsDeleted) return;
			HiddenChanged(_isHidden);
		}).CallDeferred();
	}

	[ScriptMethod]
	public void Reparent(Instance to)
	{
		Parent = to;
	}

	[ScriptMethod]
	public new Instance? GetParent()
	{
		return Parent;
	}

	[ScriptMethod]
	public void SetParent(Instance newParent)
	{
		Parent = newParent;
	}

	public virtual void HiddenChanged(bool to) { }

	internal void InvokeRobloxAncestryChanged(Instance? oldParent, Instance? newParent)
	{
		// Moving a containing model also changes script eligibility; looking only
		// at the directly moved Script misses storage templates and runtime clones.
		if (this is Script selfScript && selfScript.Compatibility) selfScript.RefreshRobloxExecutionLocation();
		Instance[] descendants = GetDescendants();
		Instance? commonParent = null;
		if (oldParent != null && newParent != null)
		{
			// Walking both chains in opposite order reaches their first
			// shared ancestor without allocating a set for each reparent.
			Instance? oldBranch = oldParent, newBranch = newParent;
			while (!ReferenceEquals(oldBranch, newBranch))
			{
				oldBranch = oldBranch == null ? newParent : oldBranch.Parent;
				newBranch = newBranch == null ? oldParent : newBranch.Parent;
			}
			commonParent = oldBranch;
		}
		foreach (Instance item in descendants)
			if (item is Script script && script.Compatibility) script.RefreshRobloxExecutionLocation();
		if (_ancestryChanged is { HasConnections: true } signal) signal.Invoke(this, newParent);
		foreach (Instance item in descendants)
			if (item._ancestryChanged is { HasConnections: true } descendantSignal) descendantSignal.Invoke(this, newParent);
		for (Instance? ancestor = oldParent; ancestor != commonParent && ancestor != null; ancestor = ancestor.Parent)
		{
			if (ancestor._descendantRemoving is not { HasConnections: true } removing) continue;
			removing.InvokeOne(this);
			foreach (Instance item in descendants) removing.InvokeOne(item);
		}
		for (Instance? ancestor = newParent; ancestor != commonParent && ancestor != null; ancestor = ancestor.Parent)
		{
			if (ancestor._descendantAdded is not { HasConnections: true } added) continue;
			added.InvokeOne(this);
			foreach (Instance item in descendants) added.InvokeOne(item);
		}
	}
}
