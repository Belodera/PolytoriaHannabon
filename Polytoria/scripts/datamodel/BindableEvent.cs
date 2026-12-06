// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Scripting;

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class BindableEvent : Instance
{
	[ScriptProperty] public PTSignal Invoked { get; private set; } = new();
	[ScriptLegacyProperty("Event")] public PTSignal RobloxEvent => Invoked;

	[ScriptMethod]
	public void Invoke(params object?[] par)
	{
		Invoked.InvokeDirect(par);
	}

	[ScriptLegacyMethod("Fire")]
	public void RobloxFire(params object?[] args) => Invoked.InvokeDirect(args);
}
