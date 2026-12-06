// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class ModuleScript : Script
{
	public ModuleScript() { }
	internal ModuleScript(ModuleScript source) : base(false)
	{
		RuntimeModuleSource = source;
		SetRuntimeScriptRoot(source.Root);
		Source = source.Source;
        Bytecode = source.Bytecode;
		Compatibility = source.Compatibility;
		PermissionFlags = source.PermissionFlags;
		IsEnabled = source.IsEnabled;
	}

	internal int? CachedLuauResultRef { get; set; } = null;
	// A state exists during initialization too. Concurrent require callers must
	// await this shared outcome rather than observing an unfinished nil result.
	internal TaskCompletionSource<int>? LuauRequireCompletion { get; set; }
	internal event Action? RuntimeInvalidated;
	internal void InvalidateRuntimeCaches()
	{
		if (RuntimeInvalidated is not { } invalidate) return;
		List<Exception>? failures = null;
		foreach (Action close in invalidate.GetInvocationList())
		{
			try { close(); }
			catch (Exception error) { (failures ??= []).Add(error); }
		}
		if (failures != null) throw new AggregateException("Module runtime invalidation failed.", failures);
	}

	public override void EnterTree()
	{
		CheckSource();
		base.EnterTree();
	}

	internal void CheckSource()
	{
		if (!Root.Network.IsServer)
		{
			if (Source == "" && Root.IsLoaded)
			{
				RequestSource();
			}
		}
	}


	private void RequestSource()
	{
		Root.Network.ScriptSync.RequestSource(this);
	}
}
