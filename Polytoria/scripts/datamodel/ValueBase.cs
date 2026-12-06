// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Scripting;

namespace Polytoria.Datamodel;

[Abstract]
public partial class ValueBase : Instance
{
	[ScriptProperty]
	public PTSignal Changed { get; private set; } = new();

	protected void InvokeChanged()
	{
		// Roblox ValueBase.Changed carries the new value, unlike Instance.Changed
		// (property name) and Polytoria's native parameterless value signal.
		if (!string.IsNullOrWhiteSpace(RobloxSourceClass))
		{
			object? value = this is StringValue { BinaryValue: { } binary } ? binary
				: this is RobloxBrickColorValue brickColor ? brickColor.RobloxValue
				: GetType().GetProperty("Value")?.GetValue(this);
			Changed.Invoke(value);
		}
		else Changed.Invoke();
	}
}
