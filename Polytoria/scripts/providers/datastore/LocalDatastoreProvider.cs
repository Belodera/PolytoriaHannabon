// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Polytoria.Providers.Datastore;

public class LocalDatastoreProvider : IDatastoreProvider
{
	private readonly Dictionary<string, object?> _data = [];
	private readonly object _dataLock = new();

	public void Connect(string key, Datamodel.Data.Datastore ds) { }

	public async Task<object?> ReadData(string key)
	{
		lock (_dataLock)
		{
			return _data.TryGetValue(key, out object? val) ? val : null;
		}
	}

	public async Task WriteData(string key, object? value)
	{
		lock (_dataLock)
		{
			if (value == null) _data.Remove(key);
			else _data[key] = value;
		}
	}

	public Task<IReadOnlyDictionary<string, object?>> ReadAllData()
	{
		lock (_dataLock)
			return Task.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?>(_data));
	}

	public void Dispose()
	{
		lock (_dataLock) _data.Clear();
		GC.SuppressFinalize(this);
	}
}
