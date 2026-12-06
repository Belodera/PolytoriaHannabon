// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using System;
using System.Text;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class StringValue : ValueBase
{
	private string _val = "";
	private RobloxBinaryString? _binary;
	internal RobloxBinaryString? BinaryValue => _binary;

	[SaveInclude, CloneInclude, SyncVar]
	public string RobloxBinaryBase64
	{
		get => _binary == null ? "" : Convert.ToBase64String(_binary.Bytes);
		set
		{
			if (value.Length == 0) { _binary = null; return; }
			SetRobloxBinaryValue(Convert.FromBase64String(value));
		}
	}

	internal void SetRobloxBinaryValue(byte[] bytes)
	{
		var previous = _binary;
		if (previous != null && previous.Bytes.AsSpan().SequenceEqual(bytes)) return;
		_binary = new RobloxBinaryString(bytes);
		_val = _binary.Text;
		InvokeChanged();
		OnPropertyChanged(nameof(Value));
		OnPropertyChanged(nameof(RobloxBinaryBase64));
	}

	[Editable, ScriptProperty]
	public string Value
	{
		get => _val;
		set
		{
			string oldVal = _val;
			bool wasBinary = _binary != null;
			_binary = null;
			_val = value;
			if (_val != oldVal || wasBinary)
			{
				InvokeChanged();
			}
			OnPropertyChanged();
			if (wasBinary) OnPropertyChanged(nameof(RobloxBinaryBase64));
		}
	}
}
