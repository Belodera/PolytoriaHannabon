// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Datamodel.Resources;
using Polytoria.Datamodel.Services;
using Polytoria.Networking;
using Polytoria.Networking.RateLimiters;
using Polytoria.Scripting;
using Polytoria.Scripting.Datatypes;
using Polytoria.Shared;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Polytoria.Datamodel;

[Instantiable, PhysicalRootStop]
public sealed partial class Tool : RigidBody
{
	// Provenance for appearance-created tools only; user clones/names do not
	// participate in the avatar loader's duplicate suppression.
	internal int AvatarAppearanceAssetID;
	private static readonly ConditionalWeakTable<Player, SlidingWindowRateLimiter> ActivationRateLimiters = [];
	private InputService? _subscribedInputService;
	private bool _droppable = true;
	private ImageAsset? _iconImage;
	private Action<Resource>? _iconImageLoadedHandler;
	private Action? _iconImageDeletedHandler;
	private int _iconImageGeneration;
	private NPC? _holder = null;
	private bool _robloxEnabled = true;
	private bool _robloxRequiresHandle = true;
	private bool _robloxManualActivationOnly;
	private RobloxCFrame _robloxGrip = RobloxCFrame.New(0, 0, 0);
	private string _robloxTextureId = "";
	private string _robloxToolTip = "";
	private RobloxEnumItem _robloxHopperBinType = new("BinType", "Script", 0);

	[Editable, ScriptLegacyProperty("CanBeDropped")]
	public bool RobloxCanBeDropped { get => Droppable; set => Droppable = value; }

	[Editable, ScriptLegacyProperty("Enabled")]
	public bool RobloxEnabled
	{
		get => _robloxEnabled;
		set
		{
			_robloxEnabled = value;
			if (!value) _browserEquipInput?.DiscardEdges();
			OnPropertyChanged();
			if (!value && _browserActivationOwner is Player owner) SetBrowserActivation(owner, false, false);
		}
	}

	[Editable, ScriptLegacyProperty("RequiresHandle")]
	public bool RobloxRequiresHandle
	{
		get => _robloxRequiresHandle;
		set
		{
			_robloxRequiresHandle = value;
			OnPropertyChanged();
			if (value && Holder is Player player && Root?.Network?.IsServer == true && !CanRobloxEquip())
				player.UnequipTool();
		}
	}

	[Editable, ScriptLegacyProperty("ManualActivationOnly")]
	public bool RobloxManualActivationOnly { get => _robloxManualActivationOnly; set { _robloxManualActivationOnly = value; OnPropertyChanged(); } }

	internal bool CanRobloxEquip() => !RobloxSourceClass.Equals("Tool", StringComparison.OrdinalIgnoreCase)
		|| !RobloxRequiresHandle || FindToolHandle() != null;

	private Physical? FindToolHandle()
	{
		bool useLegacyName = RobloxSourceClass.Equals("Tool", StringComparison.OrdinalIgnoreCase);
		foreach (Instance child in Children)
			if (child is Physical { IsDeleted: false } physical
				&& (useLegacyName ? child.LegacyName : child.Name) == "Handle") return physical;
		return null;
	}

	[ScriptLegacyProperty("Grip")]
	public RobloxCFrame RobloxGrip { get => _robloxGrip; set { _robloxGrip = value ?? RobloxCFrame.New(0, 0, 0); RefreshLegacyHeldHandleGrip(); OnPropertyChanged(); OnPropertyChanged(nameof(RobloxGripTransform)); } }
	[Editable] public Transform3D RobloxGripTransform { get => _robloxGrip.ToGodot(); set => RobloxGrip = RobloxCFrame.FromGodot(value); }
	[ScriptLegacyProperty("GripPos")]
	public PTVector3 RobloxGripPos { get => PTVector3.FromGDClass(_robloxGrip.Value.Origin); set => SetGripComponents(value.vector, _robloxGrip.Value.Basis.X, _robloxGrip.Value.Basis.Y, -_robloxGrip.Value.Basis.Z); }
	[ScriptLegacyProperty("GripRight")]
	public PTVector3 RobloxGripRight { get => PTVector3.FromGDClass(_robloxGrip.Value.Basis.X); set => SetGripComponents(_robloxGrip.Value.Origin, value.vector, _robloxGrip.Value.Basis.Y, -_robloxGrip.Value.Basis.Z ,"GripRight"); }
	[ScriptLegacyProperty("GripUp")]
	public PTVector3 RobloxGripUp { get => PTVector3.FromGDClass(_robloxGrip.Value.Basis.Y); set => SetGripComponents(_robloxGrip.Value.Origin, _robloxGrip.Value.Basis.X, value.vector, -_robloxGrip.Value.Basis.Z ,"GripUp"); }
	[ScriptLegacyProperty("GripForward")]
	public PTVector3 RobloxGripForward { get => PTVector3.FromGDClass(-_robloxGrip.Value.Basis.Z); set => SetGripComponents(_robloxGrip.Value.Origin, _robloxGrip.Value.Basis.X, _robloxGrip.Value.Basis.Y, value.vector ,"GripForward"); }
	private void SetGripComponents(Vector3 position, Vector3 right, Vector3 up, Vector3 forward,string? preferred=null)
		=> RobloxGrip = new RobloxCFrame { Value = new Transform3D(HannabonToolGripGeometry.FromComponents(right,up,forward,preferred), position) };

	[Editable, ScriptLegacyProperty("TextureId"), SyncVar, CloneInclude]
	public string RobloxTextureId
	{
		get => _robloxTextureId;
		set
		{
			string textureId = value ?? "";
			if (_robloxTextureId == textureId) return;
			_robloxTextureId = textureId;
			long? assetId = RobloxNodeAdapter.ExtractAssetId(textureId);
			if (!assetId.HasValue && long.TryParse(textureId, out long numericId)) assetId = numericId;
			if (assetId is > 0)
			{
				RobloxImageAsset image = New<RobloxImageAsset>();
				image.RobloxAssetID = assetId.Value;
				IconImage = image;
			}
			else IconImage = null;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptLegacyProperty("ToolTip")]
	public string RobloxToolTip { get => _robloxToolTip; set { _robloxToolTip = value ?? ""; OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("BinType")]
	public RobloxEnumItem RobloxHopperBinType
	{
		get => _robloxHopperBinType;
		set { _robloxHopperBinType = value ?? new("BinType", "Script", 0); OnPropertyChanged(); OnPropertyChanged(nameof(RobloxHopperBinTypeValue)); }
	}
	[Editable]
	public int RobloxHopperBinTypeValue
	{
		get => RobloxHopperBinType.Value;
		set => RobloxHopperBinType = new("BinType", value switch
		{
			0 => "Script", 1 => "GameTool", 2 => "Grab", 3 => "Clone", 4 => "Hammer", _ => "GameTool",
		}, value);
	}

	[ScriptLegacyProperty("Active")]
	public bool RobloxHopperBinActive => Holder != null;

	private double _dropEquipCooldown = 1.5;
	private Timer _equipTimer = null!;

	[Editable, ScriptProperty]
	public bool Droppable
	{
		get => _droppable;
		set
		{
			_droppable = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public ImageAsset? IconImage
	{
		get => _iconImage;
		set
		{
			if (_iconImage == value) return;
			int generation = unchecked(++_iconImageGeneration);
			if (_iconImage != null)
			{
				if (_iconImageLoadedHandler != null) _iconImage.ResourceLoaded -= _iconImageLoadedHandler;
				if (_iconImageDeletedHandler != null) _iconImage.Deleted -= _iconImageDeletedHandler;
				_iconImage.UnlinkFrom(this);
			}
			_iconImage = value;
			_iconImageLoadedHandler = null;
			_iconImageDeletedHandler = null;
			OnToolImageLoaded(null);
			if (value != null && IsCurrentIconBinding(value, generation))
			{
				value.LinkTo(this);
				_iconImageLoadedHandler = resource => OnToolImageLoaded(value, generation, resource);
				_iconImageDeletedHandler = () => OnToolImageDeleted(value, generation);
				value.ResourceLoaded += _iconImageLoadedHandler;
				value.Deleted += _iconImageDeletedHandler;

				if (value.IsResourceLoaded && value.Resource != null)
				{
					OnToolImageLoaded(value, generation, value.Resource);
				}
				else
				{
					value.QueueLoadResource();
				}
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(1.5)]
	public float DropEquipCooldown
	{
		get => (float)_dropEquipCooldown;
		set
		{
			_dropEquipCooldown = float.IsFinite(value) ? Math.Clamp(value, 0f, 3600f) : 1.5f;
			if (_equipTimer != null) _equipTimer.WaitTime = Math.Max(0.001, _dropEquipCooldown);
			OnPropertyChanged();
		}
	}

	[SyncVar, ScriptProperty]
	public NPC? Holder
	{
		get
		{
			if (_holder != null && _holder.IsDeleted)
			{
				_holder = null;
			}
			return _holder;
		}
		set
		{
			if (!ReferenceEquals(_holder, value)) ResetBrowserEquipInput();
			_holder = value;
			RefreshRegisteredToolCollisions();
			if (Root?.IsLegacyWorld == true)
                foreach (Instance child in GetDescendants())
					if (child is RigidBody body && GodotObject.IsInstanceValid(body.GDRigidBody)) body.UpdateFreeze();
			UpdateHandHold();
			RefreshLegacyHeldHandleGrip();
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public PTSignal Equipped { get; private set; } = new();

	[ScriptProperty]
	public PTSignal Unequipped { get; private set; } = new();

	[ScriptProperty]
	public PTSignal Activated { get; private set; } = new();

	[ScriptProperty]
	public PTSignal Deactivated { get; private set; } = new();

	[ScriptLegacyProperty("Selected")]
	public PTSignal RobloxSelected { get; private set; } = new();

	[ScriptLegacyProperty("Deselected")]
	public PTSignal RobloxDeselected { get; private set; } = new();

	internal Texture2D? ToolImgTexture = null!;
	internal event Action? ToolImgTextureLoaded;

	private readonly HashSet<Instance> _registeredInstances = [];
	private bool _hasDynChild = false;
	private CollisionShape3D? _toolCollision;
	private Physical? _pickupTouchHandle;
	private readonly HashSet<Physical> _pickupNameTracked = [];
	private readonly HashSet<NPC> _pendingTouchPickups = [];
	private int _equipEventGeneration;

	private bool IsCurrentIconBinding(ImageAsset asset, int generation)
		=> !IsDeleted && !asset.IsDeleted && generation == _iconImageGeneration && ReferenceEquals(_iconImage, asset);

	private void OnToolImageDeleted(ImageAsset asset, int generation)
	{
		if (!IsDeleted && generation == _iconImageGeneration && ReferenceEquals(_iconImage, asset)) IconImage = null;
	}

	private void OnToolImageLoaded(ImageAsset asset, int generation, Resource resource)
	{
		if (!IsCurrentIconBinding(asset, generation)) return;
		OnToolImageLoaded(resource);
	}

	private void OnToolImageLoaded(Resource? resource)
	{
		ToolImgTexture = (Texture2D?)resource;
		ToolImgTextureLoaded?.Invoke();
	}

	private void OnToolTouched(Physical physical)
	{
		if (physical is NPC npc && CanPickupFromWorld(npc) && _pendingTouchPickups.Add(npc))
		{
			// BodyEntered runs while Godot is flushing physics contacts. Equipping
			// reparents bodies/areas, so do it after that flush and recheck ownership.
			PT.CallDeferred(() =>
			{
				_pendingTouchPickups.Remove(npc);
				if (IsDeleted || npc.IsDeleted || npc.Root != Root || !HasAuthority) return;
				if (CanPickupFromWorld(npc) && GetBounds().Grow(3f).HasPoint(npc.GetGlobalPosition()))
					npc.EquipTool(this);
			});
		}
	}

	private bool CanPickupFromWorld(NPC npc)
	{
		if (_equipTimer == null || Root?.Environment == null) return false;
		bool dead = npc.IsDead, deleted = IsDeleted, held = Holder != null;
		bool cooldown = !_equipTimer.IsStopped(), underWorld = IsDescendantOf(Root.Environment);
		bool protectedAncestor = false;
		for (Instance? parent = Parent; parent != null && parent != Root.Environment; parent = parent.Parent)
			if (parent is Inventory or NPC or CharacterModel or Tool) { protectedAncestor = true; break; }
		return HannabonToolPickupPolicy.CanAcquire(dead, deleted, held, cooldown, underWorld, protectedAncestor, true) && CanRobloxEquip();
	}

	internal bool TryBrowserPickup(Player player)
	{
        if (!CanPickupFromWorld(player)) return false;
        Aabb pickupBounds = Root?.IsLegacyWorld == true && FindToolHandle() is Physical handle
            ? handle.GetBounds() : GetBounds();
        if (!pickupBounds.Grow(3f).HasPoint(player.GetGlobalPosition())) return false;
		player.EquipTool(this);
		return true;
	}

	public override void InitGDNode()
	{
		GDNode.AddChild(_equipTimer = new() { OneShot = true, WaitTime = Math.Max(0.001, _dropEquipCooldown) }, @internal: Node.InternalMode.Back);
		base.InitGDNode();
	}

	public override void EnterTree()
	{
		base.EnterTree();
		// The legacy equip path reparents before assigning Holder.
		bool heldUnderCharacter = HeldUnderCharacter;
        if (Root?.IsLegacyWorld == true)
        {
            // Roblox has no physical Tool wrapper. Moving Handle must not leave
            // its collision attached to a second body at the template's origin.
            CanCollide = false;
            Anchored = true;
            RegisterNoMultiMesh(this);
        }
        else if (Parent is not (Inventory or NPC) && !heldUnderCharacter)
		{
			CanCollide = true;
			Anchored = false;
			_toolCollision = new()
			{
				Shape = new BoxShape3D() { Size = GetBounds().Size },
			};
			GDNode.AddChild(_toolCollision, @internal: Node.InternalMode.Back);
			AddCollisionShape(_toolCollision);
		}
		else
		{
			CanCollide = false;
			Anchored = true;
			RegisterNoMultiMesh(this);
		}
		BindInputService(Root.Input);

		// Just in case it were reparented while still having a holder
		if (Parent is not NPC && !heldUnderCharacter && Holder != null)
		{
			Holder.InternalDetachTool();
			Holder = null;
		}

		if (HasAuthority)
		{
			Touched.Connect(OnToolTouched);
			foreach (Physical child in Children.OfType<Physical>()) TrackPickupChildName(child, true);
			RefreshPickupHandleTouch();
		}

		UpdateHandHold();
		ChildAdded.Connect(OnToolChildChanged);
		ChildRemoved.Connect(OnToolChildChanged);
	}

	public override void ExitTree()
	{
		BindInputService(null);
		UnregisterNoMultiMesh(this);
		ChildAdded.Disconnect(OnToolChildChanged);
		ChildRemoved.Disconnect(OnToolChildChanged);
		SetPickupTouchHandle(null);
		foreach (Physical child in _pickupNameTracked.ToArray()) TrackPickupChildName(child, false);

		if (_toolCollision != null)
		{
			RemoveCollisionShape(_toolCollision);
			_toolCollision = null;
		}

		if (HasAuthority)
		{
			Touched.Disconnect(OnToolTouched);
		}
		base.ExitTree();
	}

	internal void BindInputService(InputService? input)
	{
		if (ReferenceEquals(_subscribedInputService, input)) return;
		var previous = _subscribedInputService;
		_subscribedInputService = null;
		if (previous != null) previous.GodotInputEvent -= OnInput;
		if (input == null) return;
		input.GodotInputEvent += OnInput;
		_subscribedInputService = input;
	}

	private void OnToolChildChanged(Instance child)
	{
		UpdateHandHold();
		if (Root?.IsLegacyWorld == true && child is RigidBody body && GodotObject.IsInstanceValid(body.GDRigidBody))
			body.UpdateFreeze();
		if (ReferenceEquals(child, FindToolHandle())) RefreshLegacyHeldHandleGrip();
		if (HasAuthority)
		{
			if (child is Physical physical) TrackPickupChildName(physical, Children.Contains(child));
			RefreshPickupHandleTouch();
		}
		if (Root.Network.IsServer && Holder is Player player && !CanRobloxEquip())
			player.UnequipTool();
	}

	private void TrackPickupChildName(Physical child, bool track)
	{
		if (track && _pickupNameTracked.Add(child)) child.Renamed.Connect(OnPickupChildRenamed);
		else if (!track && _pickupNameTracked.Remove(child)) child.Renamed.Disconnect(OnPickupChildRenamed);
	}

	private void OnPickupChildRenamed()
	{
		RefreshLegacyHeldHandleGrip();
		RefreshPickupHandleTouch();
		if (Root.Network.IsServer && Holder is Player player && !CanRobloxEquip()) player.UnequipTool();
	}

	private void RefreshPickupHandleTouch()
	{
		bool inWorld = Holder == null && Root?.Environment is { } environment && IsDescendantOf(environment);
		SetPickupTouchHandle(inWorld ? FindToolHandle() : null);
	}

	private void SetPickupTouchHandle(Physical? handle)
	{
		if (ReferenceEquals(_pickupTouchHandle, handle)) return;
		if (_pickupTouchHandle != null) _pickupTouchHandle.Touched.Disconnect(OnToolTouched);
		_pickupTouchHandle = handle;
		if (_pickupTouchHandle != null) _pickupTouchHandle.Touched.Connect(OnToolTouched);
	}

	private void UpdateHandHold()
	{
		_hasDynChild = Children.Any(i => i is Dynamic);
		if (Holder != null && Holder.Character != null)
		{
			Holder.Character.SetBlendValue(CharacterModel.CharacterModelBlendEnum.ToolHoldRight, _hasDynChild ? 1 : 0);
		}
	}

	private void RefreshLegacyHeldHandleGrip()
	{
		if (Root?.IsLegacyWorld != true || !HasAuthority || Holder == null
			|| FindToolHandle() is not Physical handle
			|| !GodotObject.IsInstanceValid(GDNode3D) || !GDNode3D.IsInsideTree()) return;
		// New/replacement parts arrive with absolute world poses. A held Handle
		// belongs to the hand, rather than retaining that authored world offset.
		Transform3D hand = GetGlobalTransform();
		Transform3D grip = HannabonToolGripGeometry.ForAttachment(_robloxGrip.ToGodot());
		float determinant = grip.Basis.Determinant();
		if (!grip.Origin.IsFinite() || !float.IsFinite(determinant) || determinant == 0f) return;
		hand.Basis = hand.Basis.Orthonormalized();
		handle.RobloxCFrame = RobloxCFrame.FromGodot(hand * grip.AffineInverse());
	}

	public override void PreDelete()
	{
		ResetBrowserEquipInput();
		unchecked { _iconImageGeneration++; }
		if (_iconImage != null)
		{
			if (_iconImageLoadedHandler != null) _iconImage.ResourceLoaded -= _iconImageLoadedHandler;
			if (_iconImageDeletedHandler != null) _iconImage.Deleted -= _iconImageDeletedHandler;
			_iconImage.UnlinkFrom(this);
		}
		_iconImage = null;
		_iconImageLoadedHandler = null;
		_iconImageDeletedHandler = null;
		_registeredInstances.Clear();
		base.PreDelete();
		if (_browserActivationOwner is Player browserOwner) SetBrowserActivation(browserOwner, false, false);
	}

	public void OnInput(InputEvent @event)
	{
		if (Holder != Root.Players.LocalPlayer || Root.Input.IsSurfaceGuiToolInput(@event)) return;
		if (!RobloxManualActivationOnly && @event.IsActionPressed("activate"))
		{
			Activate();
		}
		if (@event.IsActionReleased("activate"))
		{
			Deactivate();
		}
	}

	[ScriptMethod]
	public void Activate()
	{
		if (!RobloxEnabled || Holder == null) return;
		bool isServer = Root.Network.IsServer;
		Activated.Invoke();
		if (!isServer && !IsDeleted) RpcId(1, nameof(NetRecvActivate));
	}

	[ScriptMethod]
	public void Deactivate()
	{
		if (!RobloxEnabled || Holder == null) return;
		bool isServer = Root.Network.IsServer;
		Deactivated.Invoke();
		if (!isServer && !IsDeleted) RpcId(1, nameof(NetRecvDeactivate));
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable, CallLocal = true)]
	private void NetRecvActivate()
	{
		if (!RobloxEnabled) return;
		if (Holder == null) return;

		// Only allow from the holder
		if (Holder is Player plr && RemoteSenderId != plr.PeerID) return;
		if (Holder is Player player && Root.Network.IsServer &&
			(!ReferenceEquals(Root.Players.GetPlayerFromPeerID(RemoteSenderId), player) || !CanAcceptActivationRequest(player))) return;

		// Only allow from server if is NPC
		if (Holder is not Player && Holder is not null && RemoteSenderId != 1) return;
		Activated.Invoke();
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable, CallLocal = true)]
	private void NetRecvDeactivate()
	{
		if (!RobloxEnabled || Holder == null) return;

		// Only allow from the holder
		if (Holder is Player plr && RemoteSenderId != plr.PeerID) return;
		if (Holder is Player player && Root.Network.IsServer &&
			(!ReferenceEquals(Root.Players.GetPlayerFromPeerID(RemoteSenderId), player) || !CanAcceptActivationRequest(player))) return;

		// Only allow from server if is NPC
		if (Holder is not Player && Holder is not null && RemoteSenderId != 1) return;
		Deactivated.Invoke();
	}

	private static bool CanAcceptActivationRequest(Player player) => ActivationRateLimiters.GetValue(player,
		static _ => new SlidingWindowRateLimiter(20, TimeSpan.FromSeconds(1))).TryAccept();

	private void RegisterNoMultiMesh(Instance instance)
	{
		// Only register if not already registered
		if (_registeredInstances.Add(instance))
		{
			if (instance is Part p)
			{
				p.OverrideNoMultiMesh = true;
				p.Root?.Bridge?.MarkDirty(p);
			}
			if (instance is Physical e)
			{
				ApplyRegisteredToolCollision(e);
			}
			foreach (Instance item in instance.GetChildren())
			{
				RegisterNoMultiMesh(item);
			}

			instance.ChildAdded.Connect(RegisterNoMultiMesh);
			instance.ChildRemoved.Connect(UnregisterNoMultiMesh);
		}
	}

	private bool HeldUnderCharacter => Holder != null && ReferenceEquals(Parent, Holder.Character)
		|| Root?.IsLegacyWorld == true && Parent is CharacterModel character
			&& character.Parent is NPC owner && ReferenceEquals(owner.Character, character);

	private void ApplyRegisteredToolCollision(Physical physical)
	{
		// A Roblox Tool wrapper is nonphysical, but its unheld parts retain
		// their authored CanCollide values. The display/multimesh registration
		// also runs for world tools; it must not make a dropped Handle fall
		// through the floor. Held tools still suppress character collisions.
		physical.OverrideCanCollideTo = false;
		physical.OverrideCanCollide = Root?.IsLegacyWorld != true || ReferenceEquals(physical, this)
			|| Parent is Inventory or NPC || HeldUnderCharacter;
		physical.UpdateCollision();
	}

	private void RefreshRegisteredToolCollisions()
	{
		foreach (Physical physical in _registeredInstances.OfType<Physical>().ToArray())
			ApplyRegisteredToolCollision(physical);
	}

	private void UnregisterNoMultiMesh(Instance instance)
	{
		// Only unregister if it was registered
		if (_registeredInstances.Remove(instance))
		{
			if (instance is Part p)
			{
				p.OverrideNoMultiMesh = false;
				p.Root?.Bridge?.MarkDirty(p);
			}
			if (instance is Physical e)
			{
				e.OverrideCanCollideTo = false;
				e.OverrideCanCollide = false;
				e.UpdateCollision();
			}

			foreach (Instance item in instance.GetChildren())
			{
				UnregisterNoMultiMesh(item);
			}

			instance.ChildAdded.Disconnect(RegisterNoMultiMesh);
			instance.ChildRemoved.Disconnect(UnregisterNoMultiMesh);
		}
	}

	[ScriptMethod, ScriptLegacyMethod("Play")]
	public void PlayAnimation(string animationName)
	{
		Holder?.Character?.Animator?.PlayOneShotAnimation(animationName);
	}

	internal void InvokeEquipped(BrowserEquipInput? input = null)
	{
		int generation = ++_equipEventGeneration;
		NPC? expectedHolder = Holder;
		CharacterModel? expectedCharacter = expectedHolder?.Character;
		long? expectedSpawn = (expectedHolder as Player)?.RobloxSpawnSequence;
		ResetBrowserEquipInput();
		if (expectedHolder is Player && Root.Network.IsServer)
		{
			_browserEquipInput = input ?? new();
			if (!RobloxEnabled) _browserEquipInput.DiscardEdges();
		}
		bool IsCurrent() => !IsDeleted && generation == _equipEventGeneration
			&& (expectedHolder == null || Holder == expectedHolder && ReferenceEquals(expectedHolder.Character, expectedCharacter))
			&& (expectedHolder is not Player player || player.RobloxSpawnSequence == expectedSpawn);
		// NOTE: HACKY!!!
		// call deferred to let scripts run first
		PT.CallDeferred(() =>
		{
			PT.CallDeferred(() =>
			{
				if (generation != _equipEventGeneration) return;
				try
				{
					if (!IsCurrent()) return;
					// Equipped callbacks can unequip, delete, or re-equip this tool
					// synchronously. Do not publish Selected for the superseded action.
					if (Holder is Player player)
					{
						RobloxMouse mouse = player.RobloxGetMouse();
						Equipped?.Invoke(mouse);
						if (!IsCurrent()) return;
						RobloxSelected?.Invoke(mouse);
						if (IsCurrent()) FinishBrowserEquipInput(player);
					}
					else
					{
						Equipped?.Invoke();
						if (IsCurrent()) RobloxSelected?.Invoke();
					}
				}
				finally
				{
					if (generation == _equipEventGeneration) ResetBrowserEquipInput();
				}
			});
		});
	}

	internal bool InvokeUnequipped()
	{
		int generation = ++_equipEventGeneration;
		ResetBrowserEquipInput();
		if (_browserActivationOwner is Player browserOwner) SetBrowserActivation(browserOwner, false);
		if (IsDeleted || generation != _equipEventGeneration) return false;
		Holder = null;
		// Holder.PropertyChanged is synchronous and may equip this tool again.
		if (IsDeleted || generation != _equipEventGeneration || Holder != null) return false;
		Unequipped?.Invoke();
		if (IsDeleted || generation != _equipEventGeneration || Holder != null) return false;
		RobloxDeselected?.Invoke();
		return !IsDeleted && generation == _equipEventGeneration && Holder == null;
	}

	internal bool InvokeDropped()
	{
		if (!InvokeUnequipped()) return false;
		if (_dropEquipCooldown > 0.05) _equipTimer.Start(_dropEquipCooldown);
		return true;
	}
}
