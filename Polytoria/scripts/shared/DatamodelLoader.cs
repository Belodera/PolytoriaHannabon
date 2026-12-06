// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Datamodel;
using Polytoria.Formats;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Script = Polytoria.Datamodel.Script;

namespace Polytoria.Shared;

public static class DatamodelLoader
{
	public static async Task LoadWorldFile(World root, string filePath, string? entryPath = null)
	{
		await LoadWorldBytes(root, File.ReadAllBytes(filePath), entryPath);
	}

	public static async Task<Instance?> LoadModelFile(World root, string filePath, Instance? parent = null)
	{
		return await LoadModelBytes(root, await File.ReadAllBytesAsync(filePath), parent);
	}

	public static async Task LoadWorldBytes(World root, byte[] data, string? entryPath = null)
	{
		// Verify through the engine's own loopback adapter before any authored
		// world scripts can load defaults after a failed persistence connection.
		if (root.Network.IsServer)
			await Polytoria.Providers.Datastore.HannabonDatastoreProvider.VerifyHostedConnection();
		string baselineExport = System.Environment.GetEnvironmentVariable("HANNABON_BROWSER_BASELINE_EXPORT") ?? "";
		string baselineWorldHash = baselineExport == "" ? "" : System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();
		PolyFileTypeEnum fileType = DetermineFileTypeFromBytes(data);
		PT.Print("Determined file type: ", fileType);
		if (fileType == PolyFileTypeEnum.PolyXML)
		{
			if (data[0] == 0xEF)
			{
				data = [.. data.Skip(3)];
			}

			// XML Format
			await XmlFormat.LoadString(root, data.GetStringFromUtf8());
		}
		else if (fileType == PolyFileTypeEnum.Packed)
		{
			// Poly Format
			PackedFormat.LoadPackedWorld(root, data, entryPath);
		}
		else if (fileType == PolyFileTypeEnum.Poly)
		{
			// Current Polytoria JSON/Zstandard world format.
			PolyFormat.LoadWorld(root, data);
		}
		if (baselineExport != "" && root.Network.IsServer)
			root.Network.ExportHannabonBrowserBaseline(baselineExport, baselineWorldHash);
	}

	public static async Task<string> GetImportFolderName(byte[] data)
	{
		PolyFileTypeEnum fileType = DetermineFileTypeFromBytes(data);
		if (fileType == PolyFileTypeEnum.PolyXML)
		{
			if (data[0] == 0xEF)
			{
				data = [.. data.Skip(3)];
			}

			XmlFormat.GameItem gameItem = XmlFormat.ParseContent(data.GetStringFromUtf8());

			return gameItem.Name ?? "Model";
		}
		else if (fileType == PolyFileTypeEnum.Packed)
		{
			PackedFormat.ModelData? modelData = PackedFormat.ReadModelData(data);

			if (modelData == null) return "";
			return modelData.Value.ModelName;
		}
		return "";
	}

	public static async Task<Instance?> LoadModelBytes(World root, byte[] data, Instance? parent = null, string? modelNameOverride = null)
	{
		parent ??= root.TemporaryContainer;

		PolyFileTypeEnum fileType = DetermineFileTypeFromBytes(data);
		string modelName = modelNameOverride ?? await GetImportFolderName(data);
		string baseFolder = Globals.ToolboxFolderName + "/" + modelName + "/";

		if (fileType == PolyFileTypeEnum.PolyXML)
		{
			if (data[0] == 0xEF)
			{
				data = [.. data.Skip(3)];
			}

			// XML Format
			Instance? m = await XmlFormat.LoadModelString(root, data.GetStringFromUtf8(), parent);

			if (m != null)
			{
				// iterate through scripts
				foreach (Instance item in m.GetDescendants())
				{
					item.ModelRoot = m;
					if (item is Script s)
					{
						string scriptPath = baseFolder + s.CreateLuaFileName();
						root.IO.WriteBytesToPath(scriptPath, s.Source.ToUtf8Buffer());
						s.LinkedScript = root.Assets.GetFileLinkByPath(scriptPath);
					}
				}
#if CREATOR
				// Save model to linked session
				if (root.LinkedSession != null)
				{
					string modelPath = baseFolder + modelName + ".model";
					root.LinkedSession.SaveModel(m, modelPath);
				}
#endif
			}
			return m;
		}
		else if (fileType == PolyFileTypeEnum.Packed)
		{
			Instance? packedModel = PackedFormat.LoadPackedModel(root, data, parent);
			if (packedModel != null)
			{
#if CREATOR
				// Save model to linked session
				if (root.LinkedSession != null)
				{
					string modelPath = baseFolder + modelName + ".model";
					root.LinkedSession.SaveModel(packedModel, modelPath);
				}
#endif
				return packedModel;
			}
		}
		else if (fileType == PolyFileTypeEnum.Poly)
		{
			return PolyFormat.LoadModel(root, data, parent);
		}
		return null;
	}

	public static async Task<PolyFileTypeEnum> DetermineFileType(string filePath)
	{
		// The classifier only examines two bytes. Do not read a whole world
		// into memory before the caller performs its actual model/world load.
		byte[] header = new byte[2];
		await using FileStream stream = new(filePath, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read,
			bufferSize: 1, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
		int count = 0;
		while (count < header.Length)
		{
			int read = await stream.ReadAsync(header, count, header.Length - count);
			if (read == 0) break;
			count += read;
		}
		return DetermineFileTypeFromBytes(count == 0 ? System.Array.Empty<byte>() : header);
	}

	public static PolyFileTypeEnum DetermineFileTypeFromBytes(byte[] data)
	{
		if (data.Length <= 0) return PolyFileTypeEnum.Empty;
		if (data[0] == 0xEF || data[0] == 0x3C)
		{
			return PolyFileTypeEnum.PolyXML;
		}
		else if (data.Length >= 2 && data[0] == 0x50 && data[1] == 0x4B)
		{
			return PolyFileTypeEnum.Packed;
		}
		else
		{
			return PolyFileTypeEnum.Poly;
		}
	}
}

public enum PolyFileTypeEnum
{
	Packed,
	Poly,
	PolyXML,
	Empty
}
