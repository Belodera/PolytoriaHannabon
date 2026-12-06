// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Resources;
using Polytoria.Datamodel.Services;
using Polytoria.Scripting;
using System;
using System.Collections.Generic;
#if CREATOR
using Polytoria.Creator.UI;
#endif
using System.Threading;

namespace Polytoria.Datamodel;

[Abstract]
public partial class Script : Instance
{
	public Script() { }
	protected Script(bool createNodes) : base(createNodes) { }
	internal ModuleScript? RuntimeModuleSource;
	public bool Ran = false;
	internal bool HasRuntimeError;
	internal int RuntimeErrorCount;
	internal string FirstRuntimeError = "";
	internal string LastRuntimeError = "";

	internal Scripting.Luau.LuaState? LuauState;
	internal Scripting.Luau.LuaState? LuauMainThread;
	internal int? LuauStateRef;
	internal int? LuauMainThreadRef;
	private bool _luauActive;
	internal bool LuauActive
	{
		get => _luauActive;
		set
		{
			if (_luauActive == value) return;

			_luauActive = value;
			SetProcess(value);
			SetPhysicsProcess(value);
		}
	}
	internal CancellationTokenSource? LuauCancellation;

	[CloneInclude]
	public byte[]? Bytecode { get; internal set; }

	internal readonly HashSet<IntPtr> LuauFunctionPointers = [];
	internal readonly HashSet<int> LuauFunctionReferences = [];
	internal readonly HashSet<int> LuauThreadReferences = [];

	private string? _source;
	private FileLinkAsset? _linkedFile;
	private bool _compatibility = false;
	private bool _isEnabled = true;

	[Editable(IsHidden = true), NoSync, CloneInclude, SaveIgnore]
	public string Source
	{
		get
		{
			if (_linkedFile != null)
			{
				byte[]? data = _linkedFile.ReadFile();
				if (data != null)
				{
					return data.GetStringFromUtf8();
				}
			}

			return _source ?? "";
		}
		set
		{
			if (string.Equals(_source, value, StringComparison.Ordinal)) return;
			_source = value;
			InvalidateLegacyAuthoredAssets();
		}
	}

	[Editable, ScriptProperty]
	public bool IsEnabled
	{
		get
		{
			return _isEnabled;
		}
		set
		{
			_isEnabled = value;
			if (_isEnabled)
			{
				TryRun();
			}
			else
			{
				Stop();
			}
#if CREATOR
			Explorer.RefreshTreeItem(this);
#endif
		}
	}

	[ScriptLegacyProperty("Disabled")]
	public bool RobloxDisabled
	{
		get => !IsEnabled;
		set => IsEnabled = !value;
	}

	[Editable, NoSync, CloneInclude, SaveInclude]
	public FileLinkAsset? LinkedScript
	{
		get => _linkedFile;
		set
		{
			if (!ReferenceEquals(_linkedFile, value)) InvalidateLegacyAuthoredAssets();
			if (_linkedFile != null && _linkedFile != value)
			{
				_linkedFile.UnlinkFrom(this);
			}
			_linkedFile = value;
			_linkedFile?.LinkTo(this);
		}
	}

	[Editable]
	public bool Compatibility
	{
		get => _compatibility;
		set
		{
			_compatibility = value;
		}
	}

	/// <summary>
	/// Determine if this script should execute
	/// </summary>
	internal bool ShouldContinue => LuauActive && (this is ModuleScript || Ran) && IsEnabled && !IsDeleted;

	internal bool IsRobloxExecutionLocation()
	{
		if (!Compatibility || this is ModuleScript) return true;
		bool executableRoot = false;
		for (Instance? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
		{
			string sourceClass = ancestor.RobloxSourceClass;
			string className = string.IsNullOrWhiteSpace(sourceClass) ? ancestor.LegacyClassName : sourceClass;
			if (className is "ServerStorage" or "ReplicatedStorage" or "StarterGui" or "StarterPack" or "StarterPlayer"
				|| ancestor == Root.TemporaryContainer) return false;
			// Imported ServerScriptService is a source-identified Folder, not the
			// native ScriptService scheduler. Only the actual top-level service is
			// executable; a folder named like a service is not an execution root.
			if (this is ServerScript && (ReferenceEquals(ancestor, Root.Environment)
				|| ReferenceEquals(ancestor, Root.ScriptService)
				|| (sourceClass == "ServerScriptService" && ReferenceEquals(ancestor.Parent, Root)))) executableRoot = true;
			// Imported player characters live under their native controller, and
			// backpacks under Player. Both are valid Roblox script locations.
			// Check the actual owned objects, not a user-supplied folder name.
			if (this is ServerScript && ancestor is NPC npc && npc.Character is { } character
				&& IsDescendantOf(character)) executableRoot = true;
			if (this is ServerScript && ancestor is Inventory inventory && inventory.Parent is Player owner
				&& ReferenceEquals(owner.Backpack, inventory)) executableRoot = true;
		}
		return executableRoot || this is ClientScript; // native client admission remains separate
	}
	private bool IsRobloxBackpackExecution()
	{
		if (!Compatibility || this is not ServerScript) return false;
		for (Instance? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
			if (ancestor is Inventory inventory && inventory.Parent is Player owner
				&& ReferenceEquals(owner.Backpack, inventory)) return true;
		return false;
	}

	internal void RefreshRobloxExecutionLocation()
	{
		if (!IsRobloxExecutionLocation()) { Stop(); return; }
        if (this is ServerScript && Root.Network.IsServer && Ran && LanguageProvider is Scripting.Luau.LuauProvider provider
            && !ReferenceEquals(provider.ActorOwner, GetActor())) Stop();
		TryRun();
	}

	public IScriptLanguageProvider LanguageProvider = null!;

	public ScriptLanguagesEnum ChosenLanguage = ScriptLanguagesEnum.Luau;
	public ScriptPermissionFlags PermissionFlags = 0;

	public void TryRun()
	{
		if (this is ModuleScript || IsDetachedTerrainCopy) return;
		for (Instance? ancestor = Parent; ancestor != null; ancestor = ancestor.Parent)
			if (ancestor is CharacterModel { RobloxCharacterPublicationPending: true }) return;
		// Clone() parents nodes before copying their properties and descendants.
		// An ancestry notification must not execute that half-built clone.
		if (!IsPropReady) return;
		if (Root.SessionType != World.SessionTypeEnum.Client) return;
		if (Ran) return;
		if (IsHidden && !IsRobloxBackpackExecution()) return;
		if (!IsEnabled) return;
		if (!IsRobloxExecutionLocation()) return;
		if (Source == "" && Bytecode == null) return;
		if ((this is ServerScript && !Root.IsLoaded) || !IsNetworkReady) return;
		if (this is ClientScript && Root.Network.IsServer) return;
		if (this is ServerScript && !Root.Network.IsServer) return;
		Run();
	}

	public void Run()
	{
		HasRuntimeError = false;
		RuntimeErrorCount = 0;
		FirstRuntimeError = "";
		LastRuntimeError = "";
		Ran = true;
		Root.ScriptService.Run(this);
	}

	public void Stop()
	{
		if (this is ModuleScript module && RuntimeModuleSource == null)
			module.InvalidateRuntimeCaches();
		if (!Ran && LuauState == null) return;
		ScriptService.Close(this);
	}

	public override void PreDelete()
	{
		InvalidateLegacyAuthoredAssets();
		if (Ran || LuauState != null)
			ScriptService.Close(this);
		base.PreDelete();
	}

	public override void Ready()
	{
		if (Root.IsLoaded)
		{
			TryRun();
		}
		base.Ready();
	}

	public override void Process(double delta)
	{
		base.Process(delta);
		if (!ShouldContinue) return;
		if (LanguageProvider == null) return;

		LanguageProvider.CallUpdate(this, delta);
	}

	public override void PhysicsProcess(double delta)
	{
		base.PhysicsProcess(delta);
		if (!ShouldContinue) return;
		if (LanguageProvider == null) return;

		LanguageProvider.CallFixedUpdate(this, delta);
	}

	public override void HiddenChanged(bool to)
	{
		if (!to)
		{
			TryRun();
		}
		base.HiddenChanged(to);
	}

	[ScriptMethod]
	public void Call(string funcName, params object?[]? args)
	{
		try
		{
			CallAsync(funcName, args);
		}
		catch
		{
			throw;
		}
	}

	[ScriptMethod]
	public async void CallAsync(string funcName, params object?[]? args)
	{
		await LanguageProvider.CallAsync(this, funcName, args);
	}

	internal string CreateLuaFileName()
	{
		if (this is ServerScript)
		{
			return $"{Name}.server.luau";
		}
		else if (this is ClientScript)
		{
			return $"{Name}.client.luau";
		}
		else
		{
			return $"{Name}.luau";
		}
	}

	[ScriptMethod(Permissions = ScriptPermissionFlags.IOWrite)]
	public void LinkWithScriptFile(string scriptPath)
	{
		LinkedScript = Root.Assets.GetFileLinkByPath(scriptPath);
	}

	public void TryCompile()
	{
		if (Bytecode != null) return;
		Root.ScriptService.CompileScript(this);
	}
}
