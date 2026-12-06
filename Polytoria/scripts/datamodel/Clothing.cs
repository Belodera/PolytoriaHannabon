// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Resources;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Clothing : Instance
{
	private ImageAsset? _asset;
	private System.Action<Resource>? _assetLoadedHandler;
	private System.Action? _assetDeletedHandler;
	private long _assetGeneration;
	private PolytorianModel? _target;

	internal Texture2D? ClothTexture;

	[Editable, ScriptProperty]
	public ImageAsset? Image
	{
		get => _asset;
		set
		{
			if (ReferenceEquals(_asset, value)) return;
			long generation = ++_assetGeneration;
			if (_asset != null)
			{
				_asset.ResourceLoaded -= _assetLoadedHandler;
				_asset.Deleted -= _assetDeletedHandler;
				_asset.UnlinkFrom(this);
			}
			_asset = value;
			_assetLoadedHandler = null;
			_assetDeletedHandler = null;
			ClothTexture = null;
			NotifyCharacter();
			if (_asset != null)
			{
				_asset.LinkTo(this);
				ImageAsset requestedAsset = _asset;
				_assetLoadedHandler = resource =>
				{
					if (!IsDeleted && !requestedAsset.IsDeleted && generation == _assetGeneration && ReferenceEquals(_asset, requestedAsset))
						OnResourceLoaded(resource);
				};
				_asset.ResourceLoaded += _assetLoadedHandler;
				_assetDeletedHandler = () =>
				{
					if (!IsDeleted && generation == _assetGeneration && ReferenceEquals(_asset, requestedAsset)) Image = null;
				};
				_asset.Deleted += _assetDeletedHandler;
				if (_asset.IsResourceLoaded && _asset.Resource != null)
				{
					_assetLoadedHandler(_asset.Resource);
				}
				else
				{
					_asset.QueueLoadResource();
				}
			}
			OnPropertyChanged();
		}
	}

	private void OnResourceLoaded(Resource resource)
	{
		if (resource is Texture2D txt2d)
		{
			ClothTexture = txt2d;
			NotifyCharacter();
		}
	}

	public override void PreDelete()
	{
		++_assetGeneration;
		if (_asset != null)
		{
			_asset.ResourceLoaded -= _assetLoadedHandler;
			_asset.Deleted -= _assetDeletedHandler;
			_asset.UnlinkFrom(this);
		}
		_asset = null;
		_assetLoadedHandler = null;
		_assetDeletedHandler = null;
		ClothTexture = null;
		NotifyCharacter();
		base.PreDelete();
	}

	private void NotifyCharacter()
	{
		_target?.QueueRenderCloth();
	}

	public override void EnterTree()
	{
		base.EnterTree();
		if (Parent is PolytorianModel c)
		{
			_target = c;
			NotifyCharacter();
		}
	}

	public override void PostIndexMove()
	{
		NotifyCharacter();
		base.PostIndexMove();
	}

	public override void ExitTree()
	{
		base.ExitTree();
		NotifyCharacter();
		_target = null;
	}
}
