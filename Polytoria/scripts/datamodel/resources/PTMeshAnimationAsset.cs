// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Shared.AssetLoaders;

namespace Polytoria.Datamodel.Resources;

[Instantiable]
public partial class PTMeshAnimationAsset : MeshAnimationAsset
{
	private uint _assetID;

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
		if (requestedAssetID == 0) return;
		AssetLoader.Singleton.GetResource(
			new() { Type = ResourceType.Mesh, ID = requestedAssetID },
			resource => OnMeshResourceLoaded(resource, requestedAssetID)
		);
	}

	private void OnMeshResourceLoaded(Resource res, uint requestedAssetID)
	{
		if (IsDeleted || AssetID != requestedAssetID) return;
		AnimationLibrary? library = null;
		if (res is PackedScene scene)
		{
			Node obj = scene.Instantiate<Node>();
			try
			{
				AnimationPlayer? animPlay = obj.GetNodeOrNull<AnimationPlayer>("AnimationPlayer");
				if (animPlay != null)
				{
					var libList = animPlay.GetAnimationLibraryList();
					if (libList.Count != 0)
					{
						AnimationLibrary lib = animPlay.GetAnimationLibrary(libList[0]);
						library = (AnimationLibrary)lib.DuplicateDeep();
					}
				}
			}
			finally
			{
				obj.Free();
				obj.Dispose();
			}
		}
		if (library != null) InvokeResourceLoaded(library);
	}
}
