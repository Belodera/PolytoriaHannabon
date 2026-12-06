// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Datamodel.Services;
using Polytoria.Providers.Datastore;
using Polytoria.Scripting;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Polytoria.Datamodel.Data;

public partial class Datastore : PersistenceScriptObject
{
	internal bool GlobalHandle;
	protected override string PersistenceClass=>GlobalHandle?"GlobalDataStore":Provider is HannabonDatastoreProvider {Ordered:true}?"OrderedDataStore":"DataStore";
	protected override bool InheritsPersistenceClass(string name)=>name=="GlobalDataStore"||base.InheritsPersistenceClass(name);
	[ScriptLegacyProperty("Name")]public string RobloxName=>_dsKey;
	private string _dsKey = null!;
	public DatastoreService DatastoreService { get; set; } = null!;

	public IDatastoreProvider Provider { get; set; } = null!;
	private Task _connection = Task.CompletedTask;
	private Exception? _loadError;
	private volatile bool _disconnected;
	internal bool IsDisconnected => _disconnected;

	[ScriptProperty, ScriptLegacyProperty("Loading")] public bool Loading { get; private set; } = true;

	[ScriptProperty, ScriptLegacyProperty("Loaded")] public PTSignal Loaded { get; private set; } = new();

	[ScriptProperty]
	public string Key => _dsKey;

	public void Connect(string key, IDatastoreProvider provider)
	{
		_dsKey = key;
		Provider = provider;
		Provider.Connect(key, this);
		_connection = CompleteConnection();
	}
	private async Task CompleteConnection()
	{
		try
		{
			if (Provider is HannabonDatastoreProvider persistent) await persistent.Ready;
			await Task.Yield();
			Loading = false;
			lock(_subscriptionGate) { if (!_disconnected) Loaded.Invoke(); }
		}
		catch (Exception error) { _loadError = error; Loading = false; }
	}
	private async Task EnsureConnected()
	{
		await _connection;
		if (_disconnected) throw new ObjectDisposedException(nameof(Datastore));
		if (_loadError != null) throw new InvalidOperationException("Datastore failed to load.", _loadError);
	}

	[ScriptMethod]
	public async Task<object?> GetAsync(string key)
	{
		await EnsureConnected();
		return await Provider.ReadData(key);
	}

	[ScriptMethod]
	public async Task SetAsync(string key, object value)
	{
		await EnsureConnected();
		await Provider.WriteData(key, value);
	}

	public async Task<object?> RobloxUpdateAsync(string key, PTFunction transform)
	{
		await EnsureConnected();
		if (Provider is HannabonDatastoreProvider persistent)
		{
			for (int attempt = 0; attempt < 12; attempt++)
			{
				var snapshot = await persistent.ReadVersioned(key);
				object?[] transformed = await transform.CallWithoutYield([snapshot.Value]);
				object? value = transformed.Length == 0 ? null : transformed[0];
				if (value == null) return null;
				await EnsureConnected();
				if (await persistent.CompareExchange(key, value, snapshot.Revision)) return value;
			}
			throw new InvalidOperationException("Conflict: key changed too frequently; retry UpdateAsync.");
		}
		object? current = await GetAsync(key);
		object?[] result = await transform.CallWithoutYield([current]);
		object? replacement = result.Length == 0 ? null : result[0];
		// Returning nil cancels an UpdateAsync transform; it must not erase data.
		if (replacement == null) return null;
		await EnsureConnected();
		await Provider.WriteData(key, replacement);
		return replacement;
	}

	[ScriptMethod]
	public async Task RemoveAsync(string key)
	{
		await EnsureConnected();
		await Provider.WriteData(key, null);
	}

	public async Task<double> RobloxIncrementAsync(string key, double delta = 1)
	{
		await EnsureConnected();
		if (!double.IsFinite(delta)) throw new ArgumentException("Increment must be finite.", nameof(delta));
		if (Provider is HannabonDatastoreProvider persistent) return await persistent.Increment(key, delta);
		object? current = await Provider.ReadData(key);
		if (current != null && !IsNumeric(current)) throw new InvalidOperationException("IncrementAsync requires a numeric stored value.");
		double next = current == null ? delta : Convert.ToDouble(current, CultureInfo.InvariantCulture) + delta;
		if (!double.IsFinite(next)) throw new InvalidOperationException("IncrementAsync result is not finite.");
		await EnsureConnected();
		await Provider.WriteData(key, next);
		return next;
	}

	public async Task<RobloxDataStorePages> RobloxGetSortedAsync(
		bool ascending = false,
		int pageSize = 32,
		double minimum = double.NegativeInfinity,
		double maximum = double.PositiveInfinity)
	{
		if (pageSize == 0) pageSize = 32;
		if (pageSize < 1 || pageSize > 100) throw new ArgumentOutOfRangeException(nameof(pageSize));
		if (double.IsNaN(minimum) || double.IsNaN(maximum) || minimum > maximum) throw new ArgumentException("Invalid ordered datastore bounds.");
		await EnsureConnected();
		IReadOnlyDictionary<string, object?> data = await Provider.ReadAllData();
		IEnumerable<KeyValuePair<string, double>> numeric = data.Where(pair => IsNumeric(pair.Value)).Select(pair =>
		{
			try { return new KeyValuePair<string, double>(pair.Key, Convert.ToDouble(pair.Value, CultureInfo.InvariantCulture)); }
			catch { return new KeyValuePair<string, double>(pair.Key, double.NaN); }
		}).Where(pair => double.IsFinite(pair.Value) && pair.Value >= minimum && pair.Value <= maximum);
		numeric = ascending
			? numeric.OrderBy(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
			: numeric.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal);
		object[] entries = numeric
			.Select(pair => (object)new Dictionary<string, object>
			{
				["key"] = pair.Key,
				["value"] = pair.Value
			}).ToArray();
		return new RobloxDataStorePages(entries, pageSize);
	}

	private static bool IsNumeric(object? value) => value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

	[ScriptMethod, ScriptLegacyMethod(nameof(Get))]
	public async void Get(string key, PTCallback? callback)
	{
		object? value;
		try
		{
			value = await GetAsync(key);
		}
		catch (Exception exception)
		{
			callback?.Invoke(null, false, exception.Message);
			return;
		}
		callback?.Invoke(value, true, null);
	}

	[ScriptMethod, ScriptLegacyMethod(nameof(Set))]
	public async void Set(string key, object value, PTCallback? callback)
	{
		try
		{
			await SetAsync(key, value);
		}
		catch (Exception exception)
		{
			callback?.Invoke(false, exception.Message);
			return;
		}
		callback?.Invoke(true);
	}

	[ScriptMethod, ScriptLegacyMethod(nameof(Remove))]
	public async void Remove(string key, PTCallback? callback)
	{
		try
		{
			await RemoveAsync(key);
		}
		catch (Exception exception)
		{
			callback?.Invoke(false, exception.Message);
			return;
		}
		callback?.Invoke(true);
	}

	[ScriptMethod]
	public void Disconnect()
	{
		lock(_subscriptionGate) {
			if (_disconnected) return;
			_disconnected = true;
			foreach (DataStoreSubscription subscription in _subscriptions) subscription.Disconnect();
			_subscriptions.Clear();
		}
		Provider.Dispose();
		Loaded.DisconnectAll();
	}
}

public sealed class RobloxDataStorePages(object[] entries, int pageSize) : PersistenceScriptObject
{
	protected override string PersistenceClass=>"DataStorePages";
	protected override bool InheritsPersistenceClass(string name)=>name=="Pages"||base.InheritsPersistenceClass(name);
	private int _offset;
	[ScriptLegacyProperty("IsFinished")]
	public bool IsFinished => _offset + pageSize >= entries.Length;

	[ScriptLegacyMethod("GetCurrentPage")]
	// object[] is the compatibility bridge's explicit multiple-return contract.
	// Pages return one Lua table, including the empty page, rather than zero or
	// several return values. A list preserves that distinction at the bridge.
	public List<object> GetCurrentPage() => entries.Skip(_offset).Take(pageSize)
		.Select(entry => entry is Dictionary<string, object> item ? (object)new Dictionary<string, object>(item) : entry).ToList();

	[ScriptLegacyMethod("AdvanceToNextPageAsync")]
	public Task AdvanceToNextPageAsync()
	{
		if (IsFinished) throw new InvalidOperationException("There are no more datastore pages.");
		_offset += pageSize;
		return Task.CompletedTask;
	}
}
