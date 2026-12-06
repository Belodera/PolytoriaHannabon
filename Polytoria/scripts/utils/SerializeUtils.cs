// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using MemoryPack;
using Polytoria.Compatibility.Roblox;
using Polytoria.Scripting.Datatypes;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace Polytoria.Utils;

public static class SerializeUtils
{
	public static byte[] Serialize(object data)
	{
		if (data is RobloxEnumItem or RobloxBrickColor or PTColor) return Serialize(data.GetType(), data);
		return MemoryPackSerializer.Serialize(data);
	}

	public static byte[] Serialize(Type type, object data)
	{
		if (data is RobloxEnumItem item)
			return MemoryPackSerializer.Serialize(new[] { item.EnumType, item.Name, item.Value.ToString(CultureInfo.InvariantCulture) });
		if (data is RobloxBrickColor brickColor)
			return MemoryPackSerializer.Serialize(brickColor.Number);
		if (data is PTColor color)
			return MemoryPackSerializer.Serialize(new[] { color.R, color.G, color.B, color.A });
		return MemoryPackSerializer.Serialize(type, data);
	}

	public static byte[] Serialize<T>(T data)
	{
		if (data is RobloxEnumItem or RobloxBrickColor or PTColor) return Serialize(data!.GetType(), data);
		return MemoryPackSerializer.Serialize(data);
	}

	public static T? Deserialize<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(byte[] data)
	{
		if (typeof(T) == typeof(RobloxEnumItem) || typeof(T) == typeof(RobloxBrickColor) || typeof(T) == typeof(PTColor))
			return (T?)Deserialize(typeof(T), data);
		return MemoryPackSerializer.Deserialize<T>(data);
	}

	public static object? Deserialize(Type cla, byte[] data)
	{
		if (cla == typeof(RobloxEnumItem))
			return RestoreRobloxEnumItem(MemoryPackSerializer.Deserialize<string[]>(data));
		if (cla == typeof(RobloxBrickColor))
			return RobloxBrickColor.New(MemoryPackSerializer.Deserialize<int>(data));
		if (cla == typeof(PTColor))
			return RestorePTColor(MemoryPackSerializer.Deserialize<float[]>(data));
		return MemoryPackSerializer.Deserialize(cla, data);
	}

	private static RobloxEnumItem RestoreRobloxEnumItem(string[]? values)
	{
		if (values is not { Length: 3 } || !int.TryParse(values[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int number))
			throw new InvalidDataException("Invalid Roblox enum network value.");
		return new RobloxEnumItem(values[0], values[1], number);
	}

	private static PTColor RestorePTColor(float[]? values)
	{
		if (values is not { Length: 4 }) throw new InvalidDataException("Invalid Roblox color network value.");
		return new PTColor { R = values[0], G = values[1], B = values[2], A = values[3] };
	}

	public static ValueTask SerializeAsync(Stream stream, object? value)
	{
		if (value is RobloxEnumItem or RobloxBrickColor or PTColor) return SerializeAsync(value.GetType(), stream, value);
		return MemoryPackSerializer.SerializeAsync(stream, value);
	}

	public static ValueTask SerializeAsync(Type t, Stream stream, object? value)
	{
		if (value is RobloxEnumItem item)
			return MemoryPackSerializer.SerializeAsync(stream, new[] { item.EnumType, item.Name, item.Value.ToString(CultureInfo.InvariantCulture) });
		if (value is RobloxBrickColor brickColor)
			return MemoryPackSerializer.SerializeAsync(stream, brickColor.Number);
		if (value is PTColor color)
			return MemoryPackSerializer.SerializeAsync(stream, new[] { color.R, color.G, color.B, color.A });
		return MemoryPackSerializer.SerializeAsync(t, stream, value);
	}

	public static ValueTask SerializeAsync<T>(Stream stream, T? value)
	{
		if (value is RobloxEnumItem or RobloxBrickColor or PTColor) return SerializeAsync(value.GetType(), stream, value);
		return MemoryPackSerializer.SerializeAsync(stream, value);
	}

	public static async ValueTask<T?> DeserializeAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(Stream stream)
	{
		if (typeof(T) == typeof(RobloxEnumItem) || typeof(T) == typeof(RobloxBrickColor) || typeof(T) == typeof(PTColor))
			return (T?)await DeserializeAsync(typeof(T), stream);
		return await MemoryPackSerializer.DeserializeAsync<T>(stream);
	}

	public static async ValueTask<object?> DeserializeAsync(Type t, Stream stream)
	{
		if (t == typeof(RobloxEnumItem))
			return RestoreRobloxEnumItem(await MemoryPackSerializer.DeserializeAsync<string[]>(stream));
		if (t == typeof(RobloxBrickColor))
			return RobloxBrickColor.New(await MemoryPackSerializer.DeserializeAsync<int>(stream));
		if (t == typeof(PTColor))
			return RestorePTColor(await MemoryPackSerializer.DeserializeAsync<float[]>(stream));
		return await MemoryPackSerializer.DeserializeAsync(t, stream);
	}
}
