// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
#if CREATOR
using Polytoria.Creator.Utils;
#endif
using Polytoria.Shared;
using Polytoria.Shared.AssetLoaders;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Polytoria.Providers.AssetLoaders;

public class PTAssetProvider : IAssetProvider
{
	private const string RootUrl = Globals.ApiEndpoint + "v1/assets/";
	private const string ServeURL = RootUrl + "serve/";
	private const string ServeMeshURL = RootUrl + "serve-mesh/";
	private const string ServeAudioURL = RootUrl + "serve-audio/";
	private readonly PTHttpClient _client = new();

	public async Task<CacheItem> LoadResource(CacheItem item)
	{
#if CREATOR
		_client.DefaultRequestHeaders["Authorization"] = PolyCreatorAPI.Token;
#endif

		string url = GetAssetServeURL(item.ID, item.Type);
		ServeResponse response = await _client.GetFromJsonAsync(url, ServeResponseGenerationContext.Default.ServeResponse);
		byte[] buffer = await _client.GetByteArrayAsync(response.Url);

		item.SizeBytes = buffer.LongLength;
		item.DirectURL = response.Url;

		CacheItem result;
		switch (item.Type)
		{
			case ResourceType.Mesh:
				result = await LoadMesh(item, buffer);
				break;
			case ResourceType.Audio:
				{
					item.Resource = new AudioStreamMP3() { Data = buffer };
					result = item;
					break;
				}
			case ResourceType.Asset:
			case ResourceType.Decal:
			case ResourceType.AssetThumbnail:
			case ResourceType.PlaceThumbnail:
			case ResourceType.PlaceIcon:
			case ResourceType.UserThumbnail:
			case ResourceType.UserHeadshot:
			case ResourceType.GuildThumbnail:
			case ResourceType.GuildBanner:
				{
					Image image = await Task.Run(() => DecodeImage(buffer, item.Resize));
					item.Resource = ImageTexture.CreateFromImage(image);
					result = item;
					break;
				}
			default: throw new NotImplementedException();
		}

		return result;
	}

	public string GetAssetServeURL(uint id, ResourceType itemType)
	{
		string url = itemType switch
		{
			ResourceType.Mesh => ServeMeshURL + id,
			ResourceType.Asset => ServeURL + id + "/asset",
			ResourceType.Decal => ServeURL + id + "/decal",
			ResourceType.Audio => ServeAudioURL + id,
			ResourceType.AssetThumbnail => ServeURL + id + "/assetThumbnail",
			ResourceType.PlaceThumbnail => ServeURL + id + "/placeThumbnail",
			ResourceType.PlaceIcon => ServeURL + id + "/placeIcon",
			ResourceType.UserThumbnail => ServeURL + id + "/userAvatar",
			ResourceType.UserHeadshot => ServeURL + id + "/userAvatarHeadshot",
			ResourceType.GuildThumbnail => ServeURL + id + "/guildIcon",
			ResourceType.GuildBanner => ServeURL + id + "/guildBanner",
			_ => throw new NotImplementedException()
		};

		return url;
	}

	public void Dispose() { }

	private static async Task<CacheItem> LoadMesh(CacheItem item, byte[] buffer)
	{
		Node3D scene = await Task.Run(() =>
		{
			GltfDocument document = new();
			GltfState state = new() { CreateAnimations = true };
			Error importError = document.AppendFromBuffer(buffer, null, state);
			if (importError != Error.Ok)
				throw new InvalidDataException($"Could not import GLTF asset: {importError}");
			return document.GenerateScene(state) as Node3D
				?? throw new InvalidDataException("Imported GLTF did not produce a 3D scene.");
		});
		try
		{
			// Remove arbitrary nodes that may come with the GLTF (eg. Rigidbodies)
			RemoveNonMeshNodes(scene);

			// Set mipmap texture filter for meshes
			SetMipmapTextureFilter(scene);
			FixNegScaleMeshes(scene);

			TaskCompletionSource<PackedScene> callback = new(TaskCreationOptions.RunContinuationsAsynchronously);

			Callable.From(() =>
			{
				try
				{
					PackedScene mesh = new();
					Error packError = mesh.Pack(scene);
					if (packError != Error.Ok)
						throw new InvalidDataException($"Could not pack imported mesh scene: {packError}");
					callback.TrySetResult(mesh);
				}
				catch (Exception exception)
				{
					callback.TrySetException(exception);
				}
				finally
				{
					scene.Free();
				}
			}).CallDeferred();

			item.Resource = await callback.Task;
			return item;
		}
		catch
		{
			if (GodotObject.IsInstanceValid(scene))
				scene.Free();
			throw;
		}
	}

	private static Image DecodeImage(byte[] buffer, Vector2I? resize)
	{
		Image image = new();
		Error loadError = image.LoadPngFromBuffer(buffer);
		if (loadError != Error.Ok || image.IsEmpty())
			throw new InvalidDataException($"Could not decode asset PNG data (decoder result: {loadError})");

		if (resize != null)
		{
			Vector2I size = resize.Value;
			if (size.X <= 0 || size.Y <= 0)
				throw new InvalidDataException($"Invalid asset resize dimensions: {size}");
			image.Resize(size.X, size.Y, Image.Interpolation.Lanczos);
			if (image.IsEmpty() || image.GetWidth() != size.X || image.GetHeight() != size.Y)
				throw new InvalidDataException($"Could not resize asset image to {size}");
		}

		FixAlphaEdgesIfNeeded(image);
		image.GenerateMipmaps();

		return image;
	}

	private static void FixAlphaEdgesIfNeeded(Image image)
	{
		if (image.DetectAlpha() == Image.AlphaMode.None) return;
		image.FixAlphaEdges();
	}

	private static void RemoveNonMeshNodes(Node node)
	{
		Stack<Node> pending = new();
		foreach (Node child in node.GetChildren()) pending.Push(child);
		while (pending.TryPop(out Node? child))
		{
			if (child is not (MeshInstance3D or Skeleton3D or AnimationPlayer or AnimationTree or BoneAttachment3D) &&
				child.GetType() != typeof(Node3D))
			{
				child.Free();
				continue;
			}
			foreach (Node descendant in child.GetChildren()) pending.Push(descendant);
		}
	}

	private static void FixNegScaleMeshes(Node node)
	{
		foreach (Node child in node.GetChildren())
		{
			FixNegScaleMeshes(child);

			if (child is MeshInstance3D meshInstance && meshInstance.Mesh is ArrayMesh original && meshInstance.Basis.Determinant() < 0 && original.GetBlendShapeCount() == 0)
			{
				ArrayMesh mesh = new();

				for (int s = 0; s < original.GetSurfaceCount(); s++)
				{
					Godot.Collections.Array arrays = original.SurfaceGetArrays(s);
					Material material = original.SurfaceGetMaterial(s);

					if (material is BaseMaterial3D baseMaterial && baseMaterial.CullMode == BaseMaterial3D.CullModeEnum.Disabled)
					{
						Vector3[] normals = arrays[(int)Mesh.ArrayType.Normal].AsVector3Array();
						for (int i = 0; i < normals.Length; i++)
						{
							normals[i] = -normals[i];
						}
						arrays[(int)Mesh.ArrayType.Normal] = normals;
					}

					mesh.AddSurfaceFromArrays(original.SurfaceGetPrimitiveType(s), arrays);
					mesh.SurfaceSetMaterial(s, material);
				}

				meshInstance.Mesh = mesh;
			}
		}
	}

	private static void SetMipmapTextureFilter(Node node)
	{
		Stack<Node> pending = new();
		foreach (Node child in node.GetChildren()) pending.Push(child);
		while (pending.TryPop(out Node? child))
		{
			foreach (Node descendant in child.GetChildren()) pending.Push(descendant);

			if (child is MeshInstance3D meshInstance && meshInstance.Mesh is Mesh mesh)
			{
				for (int s = 0; s < mesh.GetSurfaceCount(); s++)
				{
					if (meshInstance.GetActiveMaterial(s) is BaseMaterial3D material)
					{
						if (material.AlbedoTexture is ImageTexture albedoTex)
						{
							Image img = albedoTex.GetImage();
							FixAlphaEdgesIfNeeded(img);
							img.GenerateMipmaps();
							material.AlbedoTexture = ImageTexture.CreateFromImage(img);
						}

						material.TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmaps;
					}
				}
			}
		}
	}
}

internal struct ServeResponse
{
	[JsonPropertyName("url")]
	public string Url { get; set; }
}

[JsonSerializable(typeof(ServeResponse))]
[JsonSerializable(typeof(string))]
internal partial class ServeResponseGenerationContext : JsonSerializerContext { }
