// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Resources;
using Polytoria.Schemas.API;
using Polytoria.Scripting;
using Polytoria.Scripting.Datatypes;
using Polytoria.Shared;
using Polytoria.Utils;
using System.Collections.Concurrent;
using System;
using System.Threading;
using System.Net.Http;
using System.Threading.Tasks;
using Polytoria.Compatibility.Roblox;
#if CREATOR
using Polytoria.Datamodel.Creator;
#endif

namespace Polytoria.Datamodel.Services;

[Static("Insert"), ExplorerExclude, SaveIgnore]
public sealed partial class InsertService : Instance
{
	private readonly PTHttpClient _httpClient = new();
	private static readonly ConcurrentDictionary<int, APIStoreItem> _storeItemCache = [];
	private bool _insertionClosed;

	public override void PreDelete()
	{
		_insertionClosed = true;
		base.PreDelete();
	}

	private void EnsureInsertionContext(World world, CancellationToken cancellation)
	{
		cancellation.ThrowIfCancellationRequested();
		if (_insertionClosed || IsDeleted || world.IsDeleted || !ReferenceEquals(Root, world))
			throw new ObjectDisposedException(nameof(InsertService), "The insertion destination was retired.");
	}

	[ScriptLegacyMethod("LoadAsset")]
	public Task<Instance?> RobloxLoadAsset(int id) => LoadRobloxAssetAsync(id, false);

	[ScriptLegacyMethod("LoadAssetVersion")]
	public Task<Instance?> RobloxLoadAssetVersion(int id) => LoadRobloxAssetAsync(id, true);

	private async Task<Instance?> LoadRobloxAssetAsync(int id, bool isVersion)
	{
		World world = Root;
		CancellationToken cancellation = Polytoria.Scripting.Luau.LuauProvider.HostCallCancellation();
		EnsureInsertionContext(world, cancellation);
		Instance? model = await RobloxAssetImporter.LoadModel(world, id, isVersion);
		try { EnsureInsertionContext(world, cancellation); }
		catch
		{
			if (model is { IsDeleted: false }) model.ForceDelete();
			throw;
		}
		return model;
	}

	[ScriptMethod, Attributes.Obsolete("Use ModelAsync instead")]
	public async void Model(int id, PTCallback? callback = null)
	{
		try
		{
			Instance? model = await ModelAsync(id);
			callback?.Invoke(model);
		}
		catch
		{
			// Preserve the legacy callback contract: failed loads do not invoke it.
		}
	}

	[ScriptMethod]
	public NPC DefaultNPC()
	{
		var npc = New<NPC>();
		InitializeDefaultNPC(npc);
		return npc;
	}

	[ScriptMethod]
	public void InitializeDefaultNPC(NPC npc)
	{
		World world = Root;
		long characterGeneration = npc.CharacterLifecycleGeneration;
		int owner = npc.NetworkAuthority;

		// Default character
		var ptm = DefaultCharacter();
		ptm.Name = "Character";
		ptm.Parent = npc;
		ptm.LocalPosition = Vector3.Zero;
		ptm.LocalRotation = Vector3.Zero;
		ptm.LocalSize = Vector3.One;
		ptm.SetNetworkAuthority(npc.NetworkAuthority, false);
		ptm.Animator?.SetNetworkAuthority(owner, false);
		if (Root.IsLegacyWorld)
		{
			ptm.RobloxSourceClass = "Model";
			InitializeRobloxCharacterFacades(npc, ptm);
		}
		// Stage character-script clones with the complete generic shape before
		// CharacterAdded, then admit their execution only for this current life.
		if (!TryPublishDefaultCharacter(npc, ptm, characterGeneration))
		{
			if (!ptm.IsDeleted && ReferenceEquals(ptm.Parent, npc) && !ReferenceEquals(npc.Character, ptm)) ptm.Destroy();
			return;
		}
		bool OwnsCharacter() => !npc.IsDeleted && ReferenceEquals(npc.Root, world) && !ptm.IsDeleted
			&& npc.CharacterLifecycleGeneration == characterGeneration + 1 && ReferenceEquals(npc.Character, ptm);
		if (!OwnsCharacter())
		{
			if (!ptm.IsDeleted && ReferenceEquals(ptm.Parent, npc) && !ReferenceEquals(npc.Character, ptm)) ptm.Destroy();
			return;
		}

		// Jump sound
		BuiltInAudioAsset audio = New<BuiltInAudioAsset>();
		audio.AudioPreset = BuiltInAudioAsset.BuiltInAudioPresetEnum.Jump;
		var jumpSound = New<Sound>();
		jumpSound.Name = "JumpSound";
		jumpSound.Parent = npc;
		jumpSound.Volume = 0.5f;
		jumpSound.Audio = audio;
		jumpSound.Autoplay = false;
		jumpSound.Loop = false;
		jumpSound.PlayInWorld = true;
		jumpSound.SetNetworkAuthority(owner, false);

		if (!OwnsCharacter() || jumpSound.IsDeleted)
		{
			if (!jumpSound.IsDeleted && !ReferenceEquals(npc.JumpSound, jumpSound)) jumpSound.Destroy();
			return;
		}
		npc.JumpSound = jumpSound;

		jumpSound.LocalPosition = Vector3.Zero;
		jumpSound.LocalRotation = Vector3.Zero;
		jumpSound.LocalSize = Vector3.One;
	}

	private void InitializeRobloxCharacterFacades(NPC npc, PolytorianModel character)
	{
		foreach (string name in new[] { "HumanoidRootPart", "Head", "Torso", "Left Arm", "Right Arm", "Left Leg", "Right Leg" })
		{
			RobloxCharacterPart part = New<RobloxCharacterPart>();
			part.Name = name;
			part.RobloxSourceClass = "Part";
			part.Size = PTVector3.FromGDClass(name switch
			{
				"Head" => new Vector3(2, 1, 1),
				"Left Arm" or "Right Arm" or "Left Leg" or "Right Leg" => new Vector3(1, 2, 1),
				_ => new Vector3(2, 2, 1)
			});
			part.Parent = character;
			if (name is "Left Arm" or "Right Arm")
			{
				var grip = New<RobloxAttachment>();
				grip.Name = name == "Left Arm" ? "LeftGripAttachment" : "RightGripAttachment";
				grip.RobloxSourceClass = "Attachment";
				grip.CFrame = new RobloxCFrame
				{
					Value = new Transform3D(new Basis(Vector3.Right, -Mathf.Pi / 2), new Vector3(0, -part.Size.vector.Y / 2, 0))
				};
				grip.Parent = part;
			}
		}

		RobloxHumanoid humanoid = New<RobloxHumanoid>();
		humanoid.Name = "Humanoid";
		humanoid.RobloxSourceClass = "Humanoid";
		humanoid.Parent = character;
		RobloxAnimator animator = New<RobloxAnimator>();
		animator.Name = "Animator";
		animator.RobloxSourceClass = "Animator";
		animator.Parent = humanoid;

		RobloxBodyColors bodyColors = New<RobloxBodyColors>();
		bodyColors.Name = "Body Colors";
		bodyColors.RobloxSourceClass = "BodyColors";
		bodyColors.Parent = character;
	}

	[ScriptMethod]
	public PolytorianModel DefaultCharacter()
	{
		var ptm = New<PolytorianModel>();
		var animator = New<Animator>();
		animator.AutoInit = false;
		animator.Name = "Animator";
		animator.Parent = ptm;
		ptm.Animator = animator;

		return ptm;
	}

	[ScriptMethod]
	public async Task<Instance?> ModelAsync(int id)
	{
		World world = Root;
		CancellationToken cancellation = Polytoria.Scripting.Luau.LuauProvider.HostCallCancellation();
		EnsureInsertionContext(world, cancellation);
		using HttpResponseMessage msg = await _httpClient.GetAsync(Globals.ApiEndpoint.PathJoin("/v1/models/get-model?id=" + id), PTHttpClient.LargeResponseTimeoutSeconds);
		EnsureInsertionContext(world, cancellation);
		msg.EnsureSuccessStatusCode();
		byte[] modelBytes = await msg.Content.ReadAsByteArrayAsync();
		EnsureInsertionContext(world, cancellation);
		Instance? model = await DatamodelLoader.LoadModelBytes(world, modelBytes, world.TemporaryContainer);
		return model;
	}

#if CREATOR
	public async Task<Instance?> CreatorImportWebModel(int id, string? optionalName = null)
	{
		World world = Root;
		CancellationToken cancellation = Polytoria.Scripting.Luau.LuauProvider.HostCallCancellation();
		EnsureInsertionContext(world, cancellation);
		using HttpResponseMessage msg = await _httpClient.GetAsync(Globals.ApiEndpoint.PathJoin("/v1/models/get-model?id=" + id), PTHttpClient.LargeResponseTimeoutSeconds);
		EnsureInsertionContext(world, cancellation);
		msg.EnsureSuccessStatusCode();
		byte[] modelBytes = await msg.Content.ReadAsByteArrayAsync();
		EnsureInsertionContext(world, cancellation);

		if (optionalName != null)
		{
			string importFolderName = await DatamodelLoader.GetImportFolderName(modelBytes);
			EnsureInsertionContext(world, cancellation);

			if (Root.LinkedSession.FileExists(Globals.ToolboxFolderName + "/" + importFolderName + "/"))
			{
				if (!await CreatorService.Interface.PromptConfirmation(importFolderName + " already exists, do you want to update it?")) return null;
				EnsureInsertionContext(world, cancellation);
			}
		}

		Instance? model = await DatamodelLoader.LoadModelBytes(world, modelBytes, world.TemporaryContainer, optionalName);
		return model;
	}
#endif

	[ScriptMethod]
	public async Task<Clothing?> ClothingAsync(int id)
	{
		World world = Root;
		CancellationToken cancellation = Polytoria.Scripting.Luau.LuauProvider.HostCallCancellation();
		EnsureInsertionContext(world, cancellation);
		APIStoreItem storeItem = await GetStoreItemCachedAsync(id);
		EnsureInsertionContext(world, cancellation);

		PTImageAsset imageAsset = New<PTImageAsset>();
		imageAsset.ImageID = (uint)id;
		imageAsset.ImageType = ImageTypeEnum.Asset;

		Clothing clothing = New<Clothing>();
		clothing.Name = storeItem.Name;
		clothing.Image = imageAsset;

		return clothing;
	}

	[ScriptMethod]
	public async Task<Accessory?> AccessoryAsync(int id)
	{
		World world = Root;
		CancellationToken cancellation = Polytoria.Scripting.Luau.LuauProvider.HostCallCancellation();
		EnsureInsertionContext(world, cancellation);
		APIStoreItem storeItem = await GetStoreItemCachedAsync(id);
		EnsureInsertionContext(world, cancellation);
		return CreateAccessory(id, storeItem.Name, storeItem.AccessoryType);
	}

	internal Accessory CreateAccessory(int id, string name, string? accessoryType)
	{
		PTMeshAsset meshAsset = New<PTMeshAsset>();
		meshAsset.AssetID = (uint)id;

		Accessory accessory = New<Accessory>(this);
		Mesh mesh = New<Mesh>();
		mesh.Size = Vector3.One;
		mesh.Parent = accessory;
		mesh.Asset = meshAsset;

		accessory.LocalRotation = Vector3.Zero;
		mesh.LocalRotation = Vector3.Zero;
		accessory.Size = new Vector3(0.5f, 0.5f, 0.5f);

		mesh.IncludeOffset = true;
		mesh.Name = "Mesh";
		mesh.CanCollide = false;
		mesh.Anchored = true;
		accessory.Name = name;

		mesh.LocalPosition = new Vector3(0, -10.7f, 0);

		if (accessoryType == "backAccessory" || accessoryType == "frontAccessory" || accessoryType == "waistAccessory")
		{
			mesh.LocalPosition = new Vector3(0, -6.8f, 0);
			accessory.TargetAttachment = PolytorianModel.CharacterAttachmentEnum.LowerTorso;
		}
		else if (accessoryType == "neckAccessory" || accessoryType == "shoulderAccessory")
		{
			mesh.LocalPosition = new Vector3(0, -8.8f, 0);
			accessory.TargetAttachment = PolytorianModel.CharacterAttachmentEnum.UpperTorso;
		}
		else
		{
			accessory.TargetAttachment = PolytorianModel.CharacterAttachmentEnum.Head;
		}

		return accessory;
	}

	[ScriptMethod]
	public async Task<Tool?> ToolAsync(int id)
	{
		World world = Root;
		CancellationToken cancellation = Polytoria.Scripting.Luau.LuauProvider.HostCallCancellation();
		EnsureInsertionContext(world, cancellation);
		APIStoreItem storeItem = await GetStoreItemCachedAsync(id);
		EnsureInsertionContext(world, cancellation);
		return CreateTool(id, storeItem.Name);
	}

	internal Tool CreateTool(int id, string name)
	{
		PTMeshAsset meshAsset = New<PTMeshAsset>();
		meshAsset.AssetID = (uint)id;

		PTImageAsset icon = New<PTImageAsset>();
		icon.ImageID = (uint)id;
		icon.ImageType = ImageTypeEnum.AssetThumbnail;

		Tool tool = New<Tool>(this);
		Mesh mesh = New<Mesh>()!;
		mesh.Size = Vector3.One;
		mesh.Parent = tool;
		mesh.Asset = meshAsset;

		tool.Droppable = false;
		tool.IconImage = icon;

		tool.LocalRotation = Vector3.Zero;
		mesh.LocalRotation = Vector3.Zero;
		tool.Size = new Vector3(0.5f, 0.5f, 0.5f);

		mesh.IncludeOffset = true;
		mesh.Name = "Mesh";
		mesh.CanCollide = false;
		mesh.Anchored = true;
		tool.Name = name;

		mesh.LocalPosition = new Vector3(1f, -7f, -3f);

		return tool;
	}

	private static async Task<APIStoreItem> GetStoreItemCachedAsync(int id)
	{
		if (_storeItemCache.TryGetValue(id, out var cached))
			return cached;

		APIStoreItem storeItem = await PolyAPI.GetStoreItem(id);
		_storeItemCache[id] = storeItem;
		return storeItem;
	}
}
