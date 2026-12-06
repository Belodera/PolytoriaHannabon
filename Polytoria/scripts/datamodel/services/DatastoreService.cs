// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Datamodel.Data;
using Polytoria.Providers.Datastore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Polytoria.Datamodel.Services;

[Static("Datastore"), ExplorerExclude]
[SaveIgnore]
public sealed partial class DatastoreService : Instance
{
	private readonly Dictionary<string, Datastore> datastores = [];
	private readonly object datastoreGate = new();
	internal PersistenceReadCache PersistenceCache { get; } = new();

	[ScriptMethod]
	public Datastore GetDatastore(string key)
		=> OpenStore(key, "global", false, false);

	private Datastore OpenStore(string key, string scope, bool ordered, bool roblox, bool allScopes = false, string? family = null,bool globalHandle=false)
	{
		if (!Root.Network.IsServer) throw new InvalidOperationException("Datastore can only be accessed by server");
		if (string.IsNullOrEmpty(key) || (roblox ? System.Text.Encoding.UTF8.GetByteCount(key)>50 : key.EnumerateRunes().Count()>32)
			|| scope == null || (allScopes ? scope.Length != 0 : scope.Length == 0) || System.Text.Encoding.UTF8.GetByteCount(scope) > 50)
		{
			throw new ArgumentException("Datastore name or scope exceeds the platform limit.");
		}
		string resolvedFamily=family ?? (roblox ? "roblox" : "polytoria");
		string identity = $"{resolvedFamily}:{ordered}:{allScopes}:{globalHandle}:{key.Length}:{key}:{scope.Length}:{scope}";
		lock(datastoreGate) {
			if(datastores.TryGetValue(identity,out var closed) && closed.IsDisconnected) datastores.Remove(identity);
			if (!datastores.TryGetValue(identity, out Datastore? ds))
		{
			IDatastoreProvider provider;

			if (!string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("HANNABON_PERSISTENCE_URL")))
			{
				provider = new HannabonDatastoreProvider(key, scope, ordered, roblox, allScopes, family);
			}
			else if (!string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("HANNABON_SERVER_BUNDLE_RELEASE")))
			{
				throw new InvalidOperationException("Hosted persistence is unavailable; refusing to use disposable storage for a durable save.");
			}
			else if (Root.Network.IsProd && string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("HANNABON_SERVER_BUNDLE_RELEASE")))
			{
				provider = new PTDatastoreProvider();
			}
			else
			{
				provider = new LocalDatastoreProvider();
			}

			ds = new()
			{
				DatastoreService = this,GlobalHandle=globalHandle
			};
			try { ds.Connect(key, provider); }
			catch { provider.Dispose(); throw; }
			datastores.Add(identity, ds);
			}
			return ds;
		}
	}

	[ScriptLegacyMethod("GetGlobalDataStore")]
	public Datastore RobloxGetGlobalDataStore() => OpenStore("global", "global", false, true,globalHandle:true);
	internal Datastore LegacyPlayerStore() => OpenStore("LegacyPlayers", "global", false, true, false, "legacy");

	[ScriptLegacyMethod("GetDataStore")]
	public Datastore RobloxGetDataStore(string name, string? scope = "global", DataStoreOptions? options = null) => OpenStore(name, scope ?? "global", false, true, options?.AllScopes == true);

	[ScriptLegacyMethod("GetOrderedDataStore")]
	public Datastore RobloxGetOrderedDataStore(string name, string? scope = "global") => OpenStore(name, scope ?? "global", true, true);

	[ScriptLegacyMethod("ListDataStoresAsync")]
	public async Task<DataStoreRemotePages> RobloxListDataStoresAsync(string prefix = "", int pageSize = 0, string? cursor = null)
	{
		Datastore ds = OpenStore("global", "global", false, true);
		if (ds.Provider is not HannabonDatastoreProvider remote) throw new InvalidOperationException("Store enumeration requires configured durable persistence.");
		JsonObject arguments = new() { ["options"] = new JsonObject { ["prefix"] = prefix, ["limit"] = pageSize == 0 ? 32 : pageSize }, ["cursor"] = cursor };
		JsonElement page = await remote.Call("listStores", (JsonObject)arguments.DeepClone());
		return new(remote, "listStores", arguments, page, row => new DataStoreInfo(row.Clone()));
	}
}
