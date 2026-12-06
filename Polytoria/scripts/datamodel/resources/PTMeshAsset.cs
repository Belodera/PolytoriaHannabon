// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Shared.AssetLoaders;
using System;

namespace Polytoria.Datamodel.Resources;

[Instantiable]
public partial class PTMeshAsset : MeshAsset
{
	private uint _assetID;
	private ImageAsset? _texture;
	private Action? _textureDeletedHandler;
	private long _textureGeneration;

	[Editable, ScriptProperty]
	public ImageAsset? Texture
	{
		get => _texture;
		set
		{
			if (ReferenceEquals(_texture, value)) return;
			DetachTexture();

			_texture = value;
			long generation = ++_textureGeneration;
			if (_texture != null)
			{
				ImageAsset requestedTexture = _texture;
				_texture.LinkTo(this);
				_texture.ResourceLoaded += TextureLoaded;
				Action deletedHandler = () =>
				{
					if (!IsDeleted && generation == _textureGeneration && ReferenceEquals(_texture, requestedTexture))
						Texture = null;
				};
				_textureDeletedHandler = deletedHandler;
				_texture.Deleted += deletedHandler;
				if (_texture.IsResourceLoaded && _texture.Resource != null)
				{
					TextureLoaded(_texture.Resource);
				}
				else
				{
					_texture.QueueLoadResource();
				}
			}

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public uint AssetID
	{
		get => _assetID;
		set
		{
			_assetID = value;
			LoadResource();
			OnPropertyChanged();
		}
	}

	public override void LoadResource()
	{
		uint requestedAssetID = AssetID;
		AssetLoader.Singleton.GetResource(
			new() { Type = ResourceType.Mesh, ID = requestedAssetID },
			resource =>
			{
				if (IsDeleted || AssetID != requestedAssetID) return;
				InvokeResourceLoaded(resource);
			}
		);
		Texture?.LoadResource();
	}

	private void DetachTexture()
	{
		_textureGeneration++;
		if (_texture is { } texture)
		{
			texture.ResourceLoaded -= TextureLoaded;
			if (_textureDeletedHandler is { } deletedHandler) texture.Deleted -= deletedHandler;
			texture.UnlinkFrom(this);
		}
		_textureDeletedHandler = null;
		_texture = null;
	}

	public override void PreDelete()
	{
		DetachTexture();
		base.PreDelete();
	}

	private void TextureLoaded(Resource resource)
	{
		OnPropertyChanged();
	}
}
