// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Client.UI.Chat;
using Polytoria.Compatibility.Roblox;
#if CREATOR
#endif
using Polytoria.Datamodel.Services;
using Polytoria.Schemas.API;
using Polytoria.Scripting;
using Polytoria.Scripting.Datatypes;
using Polytoria.Networking;
using Polytoria.Shared;
using Polytoria.Utils;
using Polytoria.Utils.DTOs;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Polytoria.Providers.PlayerMovement;

namespace Polytoria.Datamodel;

[ExplorerExclude]
public sealed partial class Player : NPC
{
	internal Vector3 RequestedPushVelocity;
	private readonly Dictionary<Physical, Vector3> _vehiclePushDirections = new(ReferenceEqualityComparer.Instance);
	private readonly HashSet<Physical> _remoteTouchContactOwners = new(ReferenceEqualityComparer.Instance);
	private RobloxMouse? _robloxMouse;
	private static readonly ConditionalWeakTable<World, FriendshipLookupCache> FriendshipLookups = new();

	internal void TrackRemoteTouchContactOwner(Physical owner) => _remoteTouchContactOwners.Add(owner);
	internal void UntrackRemoteTouchContactOwner(Physical owner) => _remoteTouchContactOwners.Remove(owner);
	internal void ClearRemoteTouchContacts()
	{
		foreach (Physical owner in _remoteTouchContactOwners.ToArray())
			owner.EndRemoteTouchContact(this);
		_remoteTouchContactOwners.Clear();
	}

	// Friendship is symmetric. Bound successful results to this authenticated
	// room/provider and one minute, and share concurrent requests for a pair.
	private sealed class FriendshipLookupCache
	{
		private sealed class Entry
		{
			internal readonly TaskCompletionSource<bool> Completion = new();
			internal ulong CompletedAt;
		}
		private readonly Dictionary<(object Provider,int A,int B),Entry> _entries = new();
		internal Task<bool> Get(object provider,int a,int b,Func<Task<bool>> fetch)
		{
			var key=(provider,Math.Min(a,b),Math.Max(a,b));
			Entry entry;
			lock (_entries)
			{
				if (_entries.TryGetValue(key,out entry!))
				{
					if (!entry.Completion.Task.IsCompleted || entry.Completion.Task.IsCompletedSuccessfully && Time.GetTicksMsec()-entry.CompletedAt<60000)
						return entry.Completion.Task;
					_entries.Remove(key);
				}
				if (_entries.Count>=1024)
				{
					var removable=_entries.FirstOrDefault(pair=>pair.Value.Completion.Task.IsCompleted);
					if (removable.Value==null) return fetch();
					_entries.Remove(removable.Key);
				}
				entry=new();_entries.Add(key,entry);
			}
			_ = Complete();
			return entry.Completion.Task;
			async Task Complete()
			{
				try
				{
					bool result=await fetch();
					lock (_entries) entry.CompletedAt=Time.GetTicksMsec();
					entry.Completion.TrySetResult(result);
				}
				catch(Exception error)
				{
					lock (_entries) if (_entries.TryGetValue(key,out var current)&&ReferenceEquals(current,entry)) _entries.Remove(key);
					entry.Completion.TrySetException(error);
				}
			}
		}
	}

	// Preserve the oracle's deny-by-default membership behavior until authenticated
	// Hannabon group membership is supplied; these must never grant admin access.
	[ScriptLegacyMethod("IsInGroup")]
	public bool RobloxIsInGroup(int groupID) => false;
	[ScriptLegacyMethod("GetRankInGroup")]
	public int RobloxGetRankInGroup(int groupID) => 0;
	[ScriptLegacyMethod("GetRoleInGroup")]
	public string RobloxGetRoleInGroup(int groupID) => "Guest";
	[ScriptLegacyMethod("IsFriendsWith")]
	public async Task<bool> RobloxIsFriendsWith(int userID)
    {
        if (userID <= 0) throw new ArgumentOutOfRangeException(nameof(userID));
        if (UserID <= 0) throw new InvalidOperationException("The player has no authenticated runtime identity.");
        if (userID == UserID) return false;
        if (!Root.Network.IsServer) throw new InvalidOperationException("Friendship checks require the authenticated server.");
        if (HannabonLocalFriendshipFixture.TryResolveFromEnvironment(Root.Entry?.IsSoloTest == true,
            UserID, userID, out bool fixtureFriends)) return fixtureFriends;
        var store = Root.Datastore.RobloxGetGlobalDataStore();
        if (store.Provider is not Polytoria.Providers.Datastore.HannabonDatastoreProvider provider)
            throw new InvalidOperationException("The authenticated friendship service is not configured.");
        return await FriendshipLookups.GetValue(Root,static _=>new FriendshipLookupCache()).Get(provider,UserID,userID,async () => {
            var result = await provider.Call("friendship", new System.Text.Json.Nodes.JsonObject { ["playerId"] = UserID, ["userId"] = userID });
            return result.GetProperty("friends").GetBoolean();
        });
    }
	private const double MaxAFKTime = 60 * 15;
	private const float CameraHeight = 2f;
	public const string CreatorHeadScene = "res://scenes/creator/livecollab/head.tscn";
	public const string BubbleChatScene = "res://scenes/client/spatial/chat/bubble_chat.tscn";
	public const string BadgeImageDirPath = "res://assets/textures/client/ui/playerlist/badges/";
	private static readonly Dictionary<string, string> _badgePathCache = [];
	private bool _isReady = false;
	private long _deathRespawnGeneration;
	private long? _spawnAnchorOwnerGeneration;
	private bool _spawnAnchorRestoreValue;
	internal bool ClimbDebounce = false;
	internal bool JustFinishedClimbing = false;
	internal bool IsMoving = false;
	internal IPlayerMovement? PlayerMovement;
	internal Vector3 LastVelocity;
	internal Vector3 ExternalVelocity;

	private float _respawnTime = 5.0f;
	private bool _canMove = true;
	private bool _canJumpWhileClimbing = true;
	private float _sprintSpeed;
	private float _stamina = 0;
	private float _maxStamina = 3;
	private bool _useStamina = true;
	private float _staminaRegen = 1.2f;
	private float _staminaBurn = 1.2f;
	private bool _keepInventory = false;
	private bool _useHeadTurning = false;
	private int _userID;
	private bool _useBubbleChat = true;
	private bool _autoLoadAppearance = true;
	private bool _allowAnimationWhileMoving = false;
	private PlayerMovementModeEnum _movementMode = PlayerMovementModeEnum.Default;
	private PlayerRotationModeEnum _rotationMode = PlayerRotationModeEnum.Automatic;
	private Team? _team;
	private RobloxBrickColor _robloxTeamColor = RobloxBrickColor.New("Medium stone grey");
	private bool _robloxNeutral = true;
	private Color _chatColorBeforeTeam;

	internal bool SprintOverride = false;
	private float _pingStartTime = 0;
	internal bool SprintHoldAgain = false;

	private double _afkTimer;
	private bool _afkDisconnectQueued;

	internal bool teleporting = false;

	private BubbleChat _bubbleChat = null!;
	private RemoteTransform3D _remoteCamAttach = null!;
	private InputService? _lifecycleInputOwner;
	private Players? _lifecyclePlayersOwner;
	private bool _deathSignalBound;
	internal Dynamic CamAttach = null!;
	private Physical? _mouseHoveringOn;
	private Vector2 _lastHoverMousePosition;
	private Transform3D _lastHoverCameraTransform;
	private double _hoverRefreshIn;
	private bool _hasHoverQuery;
	private Transform3D _lastClimbRayTransform;
	private double _climbRayRefreshIn;
	private bool _hasClimbRayTransform;
	private Physical? _grabbing;

	private Vector3 DefaultSpawnLocation = new(0, 5, 0);
	private float _spawnProtectionDuration;
	internal event Action<APIUserInfo>? UserInfoReady;

#if CREATOR
	private bool _spawnedAtCreatorPos = false;
	private bool _spawnedAtCreatorRot = false;
#endif

	// internal peer ID
	[SyncVar]
	public int PeerID { get; set; }

	[SyncVar]
	public bool CanChat { get; set; } = false;

	[SyncVar]
	public bool IsAgeRestricted { get; set; } = false;

	internal APIUserInfo? UserInfo { get; private set; }

	internal void SetAuthenticatedUserInfo(APIUserInfo info)
	{
		_userID = info.Id;
		UserInfo = info;
		UserInfoReady?.Invoke(info);
		OnPropertyChanged(nameof(UserID));
	}

	[ScriptProperty]
	public PTSignal<string> Chatted { get; private set; } = new();

	[ScriptProperty]
	public PTSignal<Stat, object?> StatChanged { get; private set; } = new();

	[ScriptProperty]
	public PTSignal<Team?> TeamChanged { get; private set; } = new();

	[ScriptProperty]
	public PTSignal Respawned { get; private set; } = new();

	[ScriptProperty]
	public PTSignal<Physical> Grabbed { get; private set; } = new();

	[ScriptProperty]
	public PTSignal<Physical> Ungrabbed { get; private set; } = new();

	[SyncVar, ScriptProperty]
	public int UserID
	{
		get => _userID;
		internal set
		{
			_userID = value;
			if (_userID != 0)
			{
				FetchUserInfo();
			}
		}
	}

	[Editable, ScriptProperty]
	public bool CanMove
	{
		get => _canMove;
		set
		{
			_canMove = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float SprintSpeed
	{
		get => _sprintSpeed;
		set
		{
			_sprintSpeed = HannabonCharacterPhysics.NonNegativeFinite(value, _sprintSpeed);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, SyncVar(Unreliable = true, AllowAuthorWrite = true)]
	public float Stamina
	{
		get => _stamina;
		set
		{
			_stamina = Mathf.Min(HannabonCharacterPhysics.NonNegativeFinite(value, _stamina), _maxStamina);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float MaxStamina
	{
		get => _maxStamina;
		set
		{
			_maxStamina = HannabonCharacterPhysics.NonNegativeFinite(value, _maxStamina);
			_stamina = Mathf.Min(_stamina, _maxStamina);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, ScriptLegacyProperty("StaminaEnabled")]
	public bool UseStamina
	{
		get => _useStamina;
		set
		{
			_useStamina = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float StaminaRegen
	{
		get => _staminaRegen;
		set
		{
			_staminaRegen = HannabonCharacterPhysics.NonNegativeFinite(value, _staminaRegen);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float StaminaBurn
	{
		get => _staminaBurn;
		set
		{
			_staminaBurn = HannabonCharacterPhysics.NonNegativeFinite(value, _staminaBurn);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float RespawnTime
	{
		get => _respawnTime;
		set
		{
			_respawnTime = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool KeepInventory
	{
		get => _keepInventory;
		set
		{
			_keepInventory = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool UseHeadTurning
	{
		get => _useHeadTurning;
		set
		{
			_useHeadTurning = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool UseBubbleChat
	{
		get => _useBubbleChat;
		set
		{
			_useBubbleChat = value;
			_bubbleChat?.Visible = _useBubbleChat;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool AutoLoadAppearance
	{
		get => _autoLoadAppearance;
		set
		{
			_autoLoadAppearance = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool AllowAnimationWhileMoving
	{
		get => _allowAnimationWhileMoving;
		set
		{
			_allowAnimationWhileMoving = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Team? Team
	{
		get => _team;
		set
		{
			var old = _team;
			if (old != null) _robloxTeamColor = RobloxBrickColor.FromColor(old.Color);
			_team = value;
			if (value != null) _robloxTeamColor = RobloxBrickColor.FromColor(value.Color);
			RobloxNeutral = value == null;
			if (_team != old)
			{
				TeamChanged.Invoke(_team);
				Root.Teams.DispatchTeamUpdate();
				if (value != null)
				{
					if (old == null) _chatColorBeforeTeam = ChatColor;
					ChatColor = value.Color;
				}
				else
					ChatColor = _chatColorBeforeTeam;
			}
			OnPropertyChanged();
			OnPropertyChanged(nameof(RobloxTeamColor));
			OnPropertyChanged(nameof(RobloxTeamColorNumber));
		}
	}

	[SyncVar(ServerOnly = true), ScriptLegacyProperty("Neutral")]
	public bool RobloxNeutral
	{
		get => _robloxNeutral;
		set
		{
			if (_robloxNeutral == value) return;
			_robloxNeutral = value;
			OnPropertyChanged();
			Root.Teams.DispatchTeamUpdate();
		}
	}

	[ScriptLegacyProperty("TeamColor")]
	public RobloxBrickColor RobloxTeamColor
	{
		get => Team == null ? _robloxTeamColor : RobloxBrickColor.FromColor(Team.Color);
		set
		{
			// TeamColor is a stored palette value even when no Team has that color.
			// Per-player checkpoint colors need not be backed by Team instances.
			var neutral = RobloxNeutral;
			Team = Root.Teams.GetChildren().OfType<Team>().FirstOrDefault(team => !team.IsDeleted && RobloxBrickColor.FromColor(team.Color).Number == value.Number);
			_robloxTeamColor = value;
			if (Team == null) RobloxNeutral = neutral;
			OnPropertyChanged();
			OnPropertyChanged(nameof(RobloxTeamColorNumber));
		}
	}

	// Replicate the palette number rather than serializing an interpreter object.
	[SyncVar(ServerOnly = true)]
	public int RobloxTeamColorNumber
	{
		get => RobloxTeamColor.Number;
		set => RobloxTeamColor = RobloxBrickColor.New(value);
	}

	[Editable, ScriptProperty]
	public PlayerMovementModeEnum MovementMode
	{
		get => _movementMode;
		set
		{
			_movementMode = value;

			PlayerMovement = _movementMode switch
			{
				PlayerMovementModeEnum.Default => new DefaultMovement() { Root = Root, Target = this },
				_ => null,
			};

			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public PlayerRotationModeEnum RotationMode
	{
		get => _rotationMode;
		set
		{
			_rotationMode = value;
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public Physical? Grabbing => _grabbing;

	public void SetGrabbing(Physical phy)
	{
		_grabbing = phy;
		Grabbed.Invoke(phy);
	}

	public void ReleaseGrabbing()
	{
		Ungrabbed.Invoke(_grabbing);
		_grabbing = null;
	}

	[ScriptProperty]
	public int NetworkPing { get; private set; }

	[ScriptProperty, SyncVar]
	public bool IsAdmin { get; internal set; }

	[ScriptProperty, SyncVar]
	public bool IsCreator { get; internal set; }

	[ScriptProperty, SyncVar]
	public string UserRoleClass { get; internal set; } = "";

	[ScriptProperty, SyncVar]
	public Color ChatColor { get; set; } = new(1, 1, 1);

	private static readonly Color[] ChatColorPalette =
		[
			Color.FromHtml("#4e9aa8"),
			Color.FromHtml("#00a86b"),
			Color.FromHtml("#4b3f69"),
			Color.FromHtml("#d8ad39"),
			Color.FromHtml("#d6c69a"),
			Color.FromHtml("#26A69A"),
			Color.FromHtml("#7CB342"),
			Color.FromHtml("#5C6BC0"),
			Color.FromHtml("#FB7EFD"),
			Color.FromHtml("#54A0FF"),
			Color.FromHtml("#5F27CD"),
			Color.FromHtml("#01A3A4"),
			Color.FromHtml("#F368E0"),
			Color.FromHtml("#FF9F43"),
			Color.FromHtml("#1DD1A1"),
			Color.FromHtml("#48DBFB"),
			Color.FromHtml("#AB47BC"),
			Color.FromHtml("#42A5F5"),
			Color.FromHtml("#66BB6A"),
			Color.FromHtml("#FFA726"),
			Color.FromHtml("#8D6E63"),
			Color.FromHtml("#78909C"),
			Color.FromHtml("#D4E157"),
			Color.FromHtml("#B39DDB"),
		];

	public static Color ChatColorFromUserID(int userID)
	{
		return ChatColorPalette[userID % ChatColorPalette.Length];
	}

	public static string GetBadgeIconPath(Player player)
	{
		string badgeName = player.IsCreator ? "creator"
			: !string.IsNullOrEmpty(player.UserRoleClass) ? player.UserRoleClass
			: player.IsAdmin ? "admin"
			: "";

		if (string.IsNullOrEmpty(badgeName))
			return "";

		if (_badgePathCache.TryGetValue(badgeName, out string? cached))
			return cached;

		string path = BadgeImageDirPath.PathJoin(badgeName + ".png");
		string result = ResourceLoader.Exists(path) ? path : "";
		_badgePathCache[badgeName] = result;
		return result;
	}

	[ScriptProperty, Attributes.Obsolete("Use Input.IsInputFocused instead")]
	public bool IsInputFocused => Root.Input.IsInputFocused;

	[ScriptProperty]
	public bool IsLocal { get; private set; }

	[SyncVar(AllowAuthorWrite = true), ScriptProperty]
	public bool IsClimbing { get; internal set; }

	[SyncVar(AllowAuthorWrite = true), ScriptProperty]
	public Truss? ClimbingTruss { get; internal set; }

	[SyncVar(ServerOnly = true)]
	public bool IsReady
	{
		get => _isReady;
		set
		{
			bool oldVal = _isReady;
			_isReady = value;
			UpdatePlrReady();
			if (value != oldVal && value)
			{
				OnPlayerReady();
			}
			OnPropertyChanged();
		}
	}

	[ScriptProperty, SyncVar]
	public NetworkService.ClientPlatformEnum UserPlatform { get; internal set; }

	[ScriptProperty]
	public Inventory Inventory => FindChild<Inventory>("Backpack") ?? FindChild<Inventory>("Inventory")!;

	[Attributes.Obsolete("Use Inventory instead"), ScriptProperty]
	public Inventory Backpack => Inventory;

	[ScriptLegacyProperty("PlayerGui")]
	public Folder RobloxPlayerGui => FindChild<Folder>("PlayerGui")!;

	[ScriptLegacyMethod("DistanceFromCharacter", ConvertParamsToGD = false)]
	public float RobloxDistanceFromCharacter(PTVector3 position)
	{
		if (Character is not { } character) return 0;
		if (character is PolytorianModel model && GodotObject.IsInstanceValid(model.GDNode) && model.GDNode.IsInsideTree())
		{
			Node3D head = model.GetNode3DAttachment(CharacterModel.CharacterAttachmentEnum.Head);
			return Polytoria.Compatibility.Roblox.RobloxCFrame.ToRoblox(head.GlobalPosition).DistanceTo(position.vector);
		}
		return RobloxPosition.vector.DistanceTo(position.vector);
	}

	// Emotes visible in emote wheel
	public static readonly string[] EmoteWheelList =
	[
		"wave",
		"dance",
		"dance2",
		"helicopter",
		"sit",
		"agree",
		"disagree",
	];

	// List of all emotes
	public static readonly string[] EmoteList =
	[
		"wave",
		"dance",
		"helicopter",
		"sit",
		"point",
		"agree",
		"disagree",
		"scream",
		"dance2",
		"disappointed",
	];

	// Oneshot emotes
	public static readonly string[] OneShotEmoteList =
	[
		"wave",
		"point",
		"disagree",
		"agree",
		"scream",
		"disappointed",
	];

	public override void InitGDNode()
	{
		base.InitGDNode();
		CollisionLayers = 2;
		CollisionMask = 3;
	}

	public override void Init()
	{
		base.Init();
		BindLifecycleSubscriptions(Root.Input, Root.Players);

		if (Root.SessionType == World.SessionTypeEnum.Client && Root.Network.IsServer)
		{
			Inventory inventory = Globals.LoadInstance<Inventory>(Root);
			inventory.NameOverride = Root.IsLegacyWorld ? "Backpack" : "Inventory";
			if (Root.IsLegacyWorld) inventory.RobloxSourceClass = "Backpack";
			inventory.NetworkParent = this;

			if (Root.IsLegacyWorld)
			{
				Folder playerGui = Globals.LoadInstance<Folder>(Root);
				playerGui.Name = "PlayerGui";
				playerGui.RobloxSourceClass = "PlayerGui";
				playerGui.NetworkParent = this;
			}
		}

		_bubbleChat = Globals.CreateInstanceFromScene<BubbleChat>(BubbleChatScene);
		_bubbleChat.TargetPlayer = this;
		_bubbleChat.Visible = _useBubbleChat;
		GDNode.AddChild(_bubbleChat, @internal: Node.InternalMode.Back);
		ExcludeFromBounds(_bubbleChat);
	}

	public override void PreDelete()
	{
		_starterInventoryCopies.Clear();
		_deathRespawnGeneration++;
		List<Exception>? cleanupFailures = null;
		void Cleanup(Action action)
		{
			try { action(); }
			catch (Exception error) { (cleanupFailures ??= []).Add(error); }
		}

		Cleanup(UnbindLifecycleSubscriptions);
		PlayerMovement = null!;
		Cleanup(base.PreDelete);
		ThrowCleanupFailures(cleanupFailures);
	}

	/// <summary>
	/// Bind player callbacks to the concrete services that own them. Keeping
	/// those owners lets teardown succeed even after the World has removed or
	/// replaced its services.
	/// </summary>
	internal void BindLifecycleSubscriptions(InputService? input, Players? players)
	{
		if (IsDeleted) return;
		if (ReferenceEquals(_lifecycleInputOwner, input)
			&& ReferenceEquals(_lifecyclePlayersOwner, players)
			&& _deathSignalBound) return;

		UnbindLifecycleSubscriptions();
		_lifecycleInputOwner = input;
		_lifecyclePlayersOwner = players;
		try
		{
			if (input != null) input.GodotInputEvent += OnInput;
			Died.Connect(OnPlayerDied);
			_deathSignalBound = true;
			if (players != null) players.PropertyChanged.Connect(OnPlayersPropertyChanged);
		}
		catch
		{
			try { UnbindLifecycleSubscriptions(); }
			catch { }
			throw;
		}
	}

	private void UnbindLifecycleSubscriptions()
	{
		InputService? input = _lifecycleInputOwner;
		Players? players = _lifecyclePlayersOwner;
		bool deathSignalBound = _deathSignalBound;
		_lifecycleInputOwner = null;
		_lifecyclePlayersOwner = null;
		_deathSignalBound = false;
		List<Exception>? cleanupFailures = null;
		if (input != null)
		{
			try { input.GodotInputEvent -= OnInput; }
			catch (Exception error) { (cleanupFailures ??= []).Add(error); }
		}
		if (players != null)
		{
			try { players.PropertyChanged.Disconnect(OnPlayersPropertyChanged); }
			catch (Exception error) { (cleanupFailures ??= []).Add(error); }
		}
		if (deathSignalBound)
		{
			try { Died.Disconnect(OnPlayerDied); }
			catch (Exception error) { (cleanupFailures ??= []).Add(error); }
		}
		ThrowCleanupFailures(cleanupFailures);
	}

	private static void ThrowCleanupFailures(List<Exception>? failures)
	{
		if (failures is { Count: 1 }) ExceptionDispatchInfo.Capture(failures[0]).Throw();
		if (failures is { Count: > 1 }) throw new AggregateException("Player teardown failed.", failures);
	}

	private void OnPlayerTouched(Physical obj)
	{
		obj.InvokeTouched(this);
	}

	private void OnPlayerTouchEnded(Physical obj)
	{
		obj.InvokeTouchEnded(this);
	}

	public override void Ready()
	{
		base.Ready();
		OnPlayerReady();
	}

	private void UpdatePlrReady()
	{
		SetCollisionDisabled(!IsReadyForContact || IsSitting);
		GDNode3D?.Visible = _isReady;
	}

	private void SetCamRemoteAttachEnabled(bool enabled)
	{
		_remoteCamAttach.UpdatePosition = enabled;
		_remoteCamAttach.UpdateRotation = enabled;
		if (enabled == false)
		{
			CamAttach.LocalPosition = new Vector3(0, CameraHeight, 0);
		}
	}

	private void OnPlayersPropertyChanged(string propName)
	{
		if (IsDeleted) return;
		if (propName == "PlayerCollisionEnabled")
		{
			UpdatePlayerCollision();
		}
	}

	private async void FetchUserInfo()
	{
		int requestedUserID = UserID;
		try
		{
			APIUserInfo info = await PolyAPI.GetUserFromID(requestedUserID);
			if (IsDeleted || UserID != requestedUserID) return;
			UserInfo = info;
			UserInfoReady?.Invoke(info);
		}
		catch (Exception exception)
		{
			if (!IsDeleted)
				PT.PrintErr("Failed to load user info for ", requestedUserID, ": ", exception.Message);
		}
	}

	private void UpdatePlayerCollision()
	{
		if (Root.Players.PlayerCollisionEnabled)
		{
			SetCollisionMask(2, true);
		}
		else
		{
			SetCollisionMask(2, false);
		}
	}

	public override void Process(double delta)
	{
		base.Process(delta);
		if (IsLocal && IsReady) Root.Network.SampleNativeStreamingMemory();
		// AFK is independent of locomotion, including seats and admission waits.
		if (Root.Network.IsServer && Root.Network.IsHannabonBrowserPeer(PeerID))
			AfkTick(delta);
		if (!Root.Network.IsServer)
		{
			UpdateCamera(delta);
		}
		if (!IsLocal)
		{
			bool browserAuthority = Root.Network.IsServer && Root.Network.IsHannabonBrowserPeer(PeerID);
			UpdateTransformTick(delta);
			if (Root.Network.IsServer && !IsSitting && !browserAuthority)
			{
				LastVelocity = LimitOwnVelocity(LastVelocity);
				CharBody3D.Velocity = LastVelocity;
				RequestedPushVelocity = LastVelocity;
				CharBody3D.MoveAndSlide();
				CharBody3D.Velocity = LimitOwnVelocity(CharBody3D.Velocity);
				LastVelocity = Vector3.Zero;
				ApplyPushForce(delta);
			}
		}

		if (!IsLocal || !IsReady)
		{
			return;
		}
	}

	private void UpdateCamera(double delta)
	{
		if (Root.Environment.CurrentCamera?.Mode != Camera.CameraModeEnum.Scripted)
		{
			Root.Environment.CurrentCamera?.CameraProcess(delta);
		}
	}

	internal void AddStaminaTick(double delta)
	{
		if (!UseStamina) { return; }
		Stamina += (float)(delta * StaminaRegen);
		if (Stamina > MaxStamina)
		{
			Stamina = MaxStamina;
		}
	}

	internal void RemoveStaminaTick(double delta)
	{
		if (!UseStamina) { return; }
		Stamina -= (float)(delta * StaminaBurn);
		if (Stamina < 0)
		{
			Stamina = 0;
		}
	}

	private void AfkTick(double delta)
	{
		bool browserPeer = Root.Network.IsHannabonBrowserPeer(PeerID);
		if (_afkDisconnectQueued) return;
		// Self-hosted .poly rooms have WorldID == 0 just like editor tests, but
		// their browser peers are real billable players. Never exempt those peers.
		if (Root.IsLocalTest && !browserPeer) return;
		// The browser cannot interact while its authoritative snapshot and scene
		// are still being admitted. Start the five-minute human-idle clock only
		// after presentation is complete, never during a cold first load.
		if (browserPeer && !_hannabonBrowserPresentationReady)
		{
			_hannabonBrowserPresentationWaitSeconds += delta;
			if (_hannabonBrowserPresentationWaitSeconds > 6 * 60)
			{
				_afkDisconnectQueued = true;
				Root.Network.DisconnectPeer(PeerID, "The game did not finish loading in time.", NetworkService.DisconnectionCodeEnum.AFK);
				return;
			}
			_afkTimer = 0;
			return;
		}
		double maxAfkTime = browserPeer ? 60 * 5 : MaxAFKTime;

		if (_afkTimer > maxAfkTime)
		{
			_afkDisconnectQueued = true;
			const string reason = "You have been kicked from the server for being inactive for too long.";
			if (browserPeer)
				Root.Network.DisconnectPeer(PeerID, reason, NetworkService.DisconnectionCodeEnum.AFK);
			else
				Root.Network.DisconnectSelf(reason, NetworkService.DisconnectionCodeEnum.AFK);
			return;
		}

		_afkTimer += delta;

		// A headless server cannot observe browser keyboard/mouse state. Browser
		// peers reset this same per-player timer from the existing validated input
		// packet; native Polytoria peers retain the upstream local-input behavior.
		if (!browserPeer && Input.IsAnythingPressed())
		{
			_afkTimer = 0;
		}
	}

	internal void RecordHannabonBrowserActivity() => _afkTimer = 0;
	// Snapshot windows are acknowledged only after the browser has applied them.
	// Admission is allowed to be slow, but not stalled: each real window of
	// progress restarts the pre-presentation timeout without touching the
	// post-presentation five-minute human AFK clock.
	internal void RecordHannabonBrowserLoadingProgress()
	{
		if (!_hannabonBrowserPresentationReady)
			_hannabonBrowserPresentationWaitSeconds = 0;
	}
	private bool _hannabonBrowserPresentationReady;
	internal bool IsReadyForContact => IsReady &&
		(!Root.Network.IsHannabonBrowserPeer(PeerID) || _hannabonBrowserPresentationReady && HasLiveRobloxCharacter);
	private double _hannabonBrowserPresentationWaitSeconds;
	internal void MarkHannabonBrowserPresentationReady()
	{
		_hannabonBrowserPresentationReady = true;
		UpdatePlrReady();
		_afkTimer = 0;
	}

	internal void ApplyPushForce(double delta)
	{
		Dictionary<Physical, Vector3> pushDirections = _vehiclePushDirections;
		pushDirections.Clear();
		for (int i = 0; i < CharBody3D.GetSlideCollisionCount(); i++)
		{
			KinematicCollision3D collision = CharBody3D.GetSlideCollision(i);

			Node collider = (Node)collision.GetCollider();
			Physical? body = GetNetObjFromProxy(collider) as Physical
				?? Physical.GetPhysicalFromCollider(collider);
			if (body != null)
			{
				// A welded vehicle exposes many contact shapes, but all of them
				// push one rigid body. Combine their contacts before applying impulse.
				Physical owner = VehicleWeldAssembly.GetRoot(body) ?? body.PhysicalRoot ?? body;
				pushDirections[owner] = pushDirections.GetValueOrDefault(owner) - collision.GetNormal();
			}
		}
		foreach ((Physical body, Vector3 direction) in pushDirections)
			if (direction.LengthSquared() > 0.0001f && !IsRecentVehicleExitBody(body))
				body.PushFromPlayer(RequestedPushVelocity, direction, delta);
	}

	public override void PhysicsProcess(double delta)
	{
		var nativeNetwork = IsLocal && IsReady && !IsDead && Root?.Network is { IsServer: false } network ? network : null;
		Vector3 safePosition = nativeNetwork==null ? Vector3.Zero : Position;
		if (nativeNetwork != null)
		{
			bool paused = nativeNetwork.IsNativeTerrainMovementBlocked(this, delta);
			if (GameplayPaused != paused) SetStreamingGameplayPaused(paused);
			if (paused)
			{
				AfkTick(delta);
				return;
			}
		}
		base.PhysicsProcess(delta);
		if (Root.Network.IsServer && Root.Network.IsHannabonBrowserPeer(PeerID))
		{
			HoldingTool?.ExpireBrowserHeldInput(this);
			if (HoldDespawnedRobloxCharacter()) return;
			if (IsReady && _hannabonBrowserPresentationReady && !IsDead && Position.Y < Root.Environment.PartDestroyHeight)
			{
				Kill();
				return;
			}
			if (IsReady && _hannabonBrowserPresentationReady)
				Root.Network.ProcessHannabonBrowserSeatEntry(this);
			// Native Polytoria clients follow the seat in NPC.PhysicsProcess, but
			// browser players are server-authoritative and return through this path.
			// Keep the seated character attached to the server's moving VehicleSeat.
			if (IsReady && _hannabonBrowserPresentationReady && IsSitting
				&& SittingIn is Seat browserSeat && !browserSeat.IsDeleted)
			{
				Velocity = Vector3.Zero;
				Position = browserSeat.Position + browserSeat.GDNode3D.GlobalBasis.Orthonormalized() * SeatOffset;
				Quaternion = browserSeat.SitDirectionLocked
					? browserSeat.Quaternion
					: new Quaternion(Up, browserSeat.Up) * Quaternion;
			}
			if (IsReady && _hannabonBrowserPresentationReady && IsSitting)
				Root.Network.ProcessHannabonBrowserVehicleInput(this, delta);
			// MoveAndSlide uses the physics timestep. Never run it on render ticks,
			// or before the viewer has admitted its world and spawn presentation.
			if (IsReady && _hannabonBrowserPresentationReady && !IsSitting && !Anchored)
			{
				if (Position.Y < Root.Environment.PartDestroyHeight)
				{
					Kill();
					return;
				}
				UpdateClimbingContact(delta);
				Root.Network.ProcessHannabonBrowserMovement(this, delta);
				ApplyPushForce(delta);
			}
			if (IsReady && _hannabonBrowserPresentationReady)
			{
				UpdateCurrentTransformCache();
				Root.Network.PublishHannabonBrowserPlayerPose(this);
			}
			return;
		}

		if (Root.SessionType != World.SessionTypeEnum.Client || !IsLocal || !IsReady) { return; }

		if (Character is PolytorianModel pt && pt.Ragdolling)
		{
			// ragdoll camera update
			UpdateCamera(delta);
			return;
		}

		UpdateMouseHover(delta);

		UpdateClimbingContact(delta);

		if (Anchored)
		{
			// just in case it's anchored cuz ragdoll
			if (Character is PolytorianModel pt2 && pt2.Ragdolling == false)
			{
				UpdateCamera(delta);
			}
			AfkTick(delta);
			return;
		}

		Camera? cam = Root.Environment.CurrentCamera;

		// Apply camera modifier if enabled
		if (UseHeadTurning && cam != null && cam.Mode == Camera.CameraModeEnum.Follow && cam.Target == CamAttach)
		{
			Character?.ApplyCameraModifier(cam);
		}

		if (IsSitting)
		{
			AddStaminaTick(delta);
			UpdateCamera(delta);
			AfkTick(delta);
			return;
		}

		if (PlayerMovement != null)
		{
			var snapshot = PlayerMovement.SampleInput(delta);
			PlayerMovement.ProcessInput(snapshot);
		}
		else IsMoving = Velocity.Length() > 0.01f;
		if (nativeNetwork != null && nativeNetwork.IsNativeTerrainMovementBlocked(this,0))
		{
			Position=safePosition;
			SetStreamingGameplayPaused(true);
			AfkTick(delta);
			return;
		}
		if (IsMoving && !AllowAnimationWhileMoving) Character?.Animator?.StopAnimation();
		AfkTick(delta);
		ApplyPushForce(delta);
	}

	private void UpdateClimbingContact(double delta)
	{
		if (!RobloxClimbingEnabled) { EndClimb(); return; }
		Transform3D characterTransform = GDNode3D.GlobalTransform;
		_climbRayRefreshIn -= delta;
		if (!_hasClimbRayTransform || _climbRayRefreshIn <= 0
			|| !characterTransform.IsEqualApprox(_lastClimbRayTransform))
		{
			if (Root.IsRobloxCompatibilityWorld) FootFwdRaycast.CollisionMask = CharBody3D.CollisionMask;
			FootFwdRaycast.ForceRaycastUpdate();
			_lastClimbRayTransform = characterTransform;
			_climbRayRefreshIn = 0.1;
			_hasClimbRayTransform = true;
		}
		if (FootFwdRaycast.IsColliding())
		{
			Node collider = (Node)FootFwdRaycast.GetCollider();
			if (collider != null && (GetNetObjFromProxy(collider) as Physical
				?? Physical.GetPhysicalFromCollider(collider)) is Truss truss)
			{
				if (!truss.Climbable)
				{
					EndClimb();
					ClimbDebounce = false;
				}
				else if (IsClimbing)
				{
					// The foot ray can move directly from one ladder into another
					// without a non-truss frame. Keep the speed source current.
					ClimbingTruss = truss;
				}
				else if (!ClimbDebounce)
				{
					ClimbingTruss = truss;
					_canJumpWhileClimbing = false;
					IsClimbing = true;
					Character?.PlayClimb();
				}
			}
			else
			{
				EndClimb();
				ClimbDebounce = false;
			}
		}
		else
		{
			EndClimb();
			ClimbDebounce = false;
		}

	}

	private void UpdateMouseHover(double delta)
	{
		Camera? camera = Root.Environment.CurrentCamera;
		if (camera == null)
		{
			SetMouseHoverTarget(null);
			_hasHoverQuery = false;
			return;
		}

		Vector2 mousePosition = Root.Input.MousePosition;
		Transform3D cameraTransform = camera.GDNode3D.GlobalTransform;
		_hoverRefreshIn -= delta;
		if (_hasHoverQuery && _hoverRefreshIn > 0 && mousePosition == _lastHoverMousePosition
			&& cameraTransform.IsEqualApprox(_lastHoverCameraTransform)) return;

		_hasHoverQuery = true;
		_hoverRefreshIn = 0.1;
		_lastHoverMousePosition = mousePosition;
		_lastHoverCameraTransform = cameraTransform;
		Environment.RayResult? ray = camera.ScreenPointToRay(mousePosition, passthroughMask: 1 << 0);
		SetMouseHoverTarget(ray?.Instance as Physical);
	}

	private void SetMouseHoverTarget(Physical? target)
	{
		if (ReferenceEquals(_mouseHoveringOn, target)) return;
		_mouseHoveringOn?.InvokeMouseExit();
		_mouseHoveringOn = target;
		_mouseHoveringOn?.InvokeMouseEnter();
	}

	internal void JumpFromHannabonBrowserInput()
	{
		// Native key handling re-arms jump-off before calling Jump(). The browser
		// sends an input snapshot instead, so reproduce that edge explicitly.
		_canJumpWhileClimbing = true;
		Jump();
	}

	internal void EndClimb()
	{
		if (!IsClimbing) { return; }
		IsClimbing = false;
		JustFinishedClimbing = true;
		ClimbingTruss = null;
		Character?.SetAnimSpeed(1);
	}

	private void SendPing()
	{
		_pingStartTime = Time.GetTicksMsec();
		RpcId(1, nameof(NetPingRecv));
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetPingRecv()
	{
		RpcId(PeerID, nameof(NetPong));
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable)]
	private async void NetPong()
	{
		int peerID = PeerID;
		if (!Root.Network.IsCurrentPlayerSession(this)) return;
		NetworkPing = (int)Math.Round(Time.GetTicksMsec() - _pingStartTime);
		await Globals.Singleton.WaitAsync(1);
		if (IsDeleted || PeerID != peerID || !Root.Network.IsServer
			|| !Root.Network.IsCurrentPlayerSession(this)) return;
		SendPing();
	}

	public void OnInput(InputEvent @event)
	{
		if (IsDeleted) return;
		if (Root.SessionType != World.SessionTypeEnum.Client) { return; }
		if (!IsLocal || !Root.Input.IsGameFocused) { return; }
		_robloxMouse?.HandleInput(@event);

		if (@event.IsActionPressed("activate"))
		{
			Environment.RayResult? ray = Root.Environment.CurrentCamera?.ScreenPointToRay(Root.Input.MousePosition, passthroughMask: 1 << 1);
			if (ray.HasValue && ray.Value.Instance is Physical p)
			{
				p.InvokeRobloxClick(this);
			}
		}

		if (@event.IsActionPressed("toggle_freecam") && (IsAdmin || IsCreator))
		{
			if (Root.Environment.CurrentCamera?.Mode == Camera.CameraModeEnum.Free)
			{
				Root.Environment.CurrentCamera.Mode = Camera.CameraModeEnum.Follow;
				CanMove = true;
			}
			else
			{
				Root.Environment.CurrentCamera?.Mode = Camera.CameraModeEnum.Free;
				CanMove = false;
			}
		}

		if (IsDead) { return; }

		if (@event.IsActionPressed("jump"))
		{
			// Ignore jump command if is custom
			if (MovementMode == PlayerMovementModeEnum.Scripted) return;
			if (!CanMove || GameplayPaused) return;
			_canJumpWhileClimbing = true;
			Jump();
		}
		else if (@event.IsActionPressed("toggle_sprint"))
		{
			SprintOverride = !SprintOverride;
		}
		else if (@event.IsActionPressed("drop_tool"))
		{
			DropTool();
		}
	}

	[ScriptLegacyMethod("GetMouse")]
	public RobloxMouse RobloxGetMouse()
	{
		_robloxMouse ??= new(this);
		_robloxMouse.Refresh();
		return _robloxMouse;
	}

	private async void OnPlayerDied()
	{
		// The browser player has no native local-player flag on the server.
		// Release there too, through the generation-checked existing lifecycle.
		if (IsLocal || Root.Network.IsServer) UnequipTool();
		Velocity = Vector3.Zero;
		if (!Root.Network.IsServer) return; // Respawn on server only
		if (!Root.Network.IsCurrentPlayerSession(this)) return;
		if (Root.IsLegacyWorld && !Root.Players.RobloxCharacterAutoLoads) return;

		// A manual LoadCharacter/reset or a later death supersedes this delayed
		// callback. The player may also have been removed while the timer yielded.
		long generation = ++_deathRespawnGeneration;
		await Globals.Singleton.WaitAsync(RespawnTime);
		if (IsDeleted || generation != _deathRespawnGeneration || !Root.Network.IsServer
			|| !Root.Network.IsCurrentPlayerSession(this)) return;
		Respawn();
	}

	// Emit when network has received LocalPlayer, This can also be used to initialize localplayer
	internal void OnNetReady()
	{
		IsLocal = true;
		SendPing();

		CamAttach = Globals.LoadInstance<Dynamic>(Root);
		CamAttach.Name = "CameraAttachment";
		CamAttach.Parent = this;
		CamAttach.AutoUpdateNetTransform = false;

		_remoteCamAttach = new();
		Character?.GetAttachment(CharacterModel.CharacterAttachmentEnum.Head).GDNode.AddChild(_remoteCamAttach, @internal: Node.InternalMode.Back);
		_remoteCamAttach.RemotePath = _remoteCamAttach.GetPathTo(CamAttach.GDNode3D);

		SetCamRemoteAttachEnabled(false);

		Camera? cam = Root.Environment.CurrentCamera;
		if (cam == null) return;
		cam.Target = CamAttach;
		cam.UpdateCameraSelf = false;
		cam.FirstPersonEntered.Connect(OnFirstPersonEntered);
		cam.FirstPersonExited.Connect(OnFirstPersonExited);

		// Listen to touch events
		Touched.Connect(OnPlayerTouched);
		TouchEnded.Connect(OnPlayerTouchEnded);
		EnableCanTouch();

		// Disable auto update, this will be updated manually
		AutoUpdateNetTransform = false;

		if (Character is PolytorianModel ptc)
		{
			ptc.RagdollStarted.Connect(OnRagdollStarted);
			ptc.RagdollStopped.Connect(OnRagdollStopped);
		}
	}

	// Emit when this player is ready, fired for everyone
	private void OnPlayerReady()
	{
		SetNetworkAuthority(PeerID);
		UpdatePlayerCollision();
		UpdatePlrReady();
	}

	private void OnRagdollStarted()
	{
		SetCamRemoteAttachEnabled(true);
	}

	private void OnRagdollStopped()
	{
		SetCamRemoteAttachEnabled(false);
	}

	internal void PlayEmote(string emoteName)
	{
		if (IsSitting || IsDead) return;
		if (!EmoteList.Contains(emoteName)) return;
		bool isOneShot = false;
		if (OneShotEmoteList.Contains(emoteName))
		{
			isOneShot = true;
		}

		Character?.Animator?.StopAnimation();
		Character?.Animator?.StopOneShotAnimation();

		if (isOneShot)
		{
			Character?.Animator?.PlayOneShotAnimation("emote_" + emoteName);
		}
		else
		{
			Character?.Animator?.PlayAnimation("emote_" + emoteName);
		}
	}

	internal void InvokeChatted(string msg)
	{
		Chatted.Invoke(msg);
	}

	protected override bool CanJumpFromClimb => _canJumpWhileClimbing && IsClimbing;

	public override void Jump()
	{
		base.Jump();
		if (_canJumpWhileClimbing && JumpPower > 0)
		{
			if (IsClimbing)
			{
				EndClimb();
				// Contact loss clears ladder velocity, but must not cancel the
				// upward impulse that base.Jump just applied for a jump-off.
				JustFinishedClimbing = false;
				ClimbDebounce = true;
			}
		}
	}

	private void OnFirstPersonEntered()
	{
		if (Character == null) return;
		Character.GDNode3D.Visible = false;
		_bubbleChat.Visible = false;
	}

	private void OnFirstPersonExited()
	{
		if (Character == null) return;
		Character.GDNode3D.Visible = true;
		_bubbleChat.Visible = true;
	}

	public Task WarpToSpawnPoint() => WarpToSpawnPointCore(null, null);

	private async Task WarpToSpawnPointCore(long? spawnGeneration, CharacterModel? spawnCharacter)
	{
		EnsureSpawnRequestCurrent();
		Entity? selectedSpawn = SelectCompatibleSpawnPoint();
		Vector3 spawnPosition = selectedSpawn == null ? DefaultSpawnLocation
			: selectedSpawn.Position + selectedSpawn.Up * (selectedSpawn.Size.Y / 2 + 3.0f);
		Quaternion spawnRotation = selectedSpawn == null ? new Quaternion(Vector3.Up, Vertical)
			: new Quaternion(selectedSpawn.Up, Vertical) * selectedSpawn.Quaternion;
		var terrainReady = Root.Network?.PrepareNativeTerrainSpawn(this, RobloxCFrame.ToRoblox(spawnPosition))
			?? Task.CompletedTask;
		bool keepAnchored = Anchored;
		if (spawnGeneration.HasValue)
		{
			if (_spawnAnchorOwnerGeneration.HasValue)
			{
				// Transfer the original anchor value to the new request instead of
				// treating the previous request's temporary anchor as intentional.
				keepAnchored = _spawnAnchorRestoreValue;
				_spawnAnchorOwnerGeneration = spawnGeneration.Value;
			}
			else if (!terrainReady.IsCompleted)
			{
				_spawnAnchorRestoreValue = keepAnchored;
				_spawnAnchorOwnerGeneration = spawnGeneration.Value;
			}
		}
		if (!terrainReady.IsCompleted) Anchored = true;
		try
		{
			await terrainReady;
			EnsureSpawnRequestCurrent();
			_spawnProtectionDuration = selectedSpawn is Part { RobloxSourceClass: "SpawnLocation" } spawnPad
				? spawnPad.RobloxSpawnDuration
				: 0f;
			Position = spawnPosition;
			Quaternion = spawnRotation;

			// Spawn at custom position and rotation
#if CREATOR
			if (Root.Entry != null && Root.Entry.DebugSpawnPos != null && Root.Entry.DebugSpawnRot != null)
			{
				if (!_spawnedAtCreatorPos)
				{
					_spawnedAtCreatorPos = true;
					Position = Root.Entry.DebugSpawnPos.Value;
				}
				if (!_spawnedAtCreatorRot)
				{
					_spawnedAtCreatorRot = true;
					Rotation = new(
						0,
						Root.Entry.DebugSpawnRot.Value,
						0
					);
					while (Root.Environment.CurrentCamera == null)
					{
						await Task.Delay(100);
						EnsureSpawnRequestCurrent();
					}
					EnsureSpawnRequestCurrent();
					Root.Environment.CurrentCamera.RotationOffset = new Vector3(
						0,
						Root.Entry.DebugSpawnRot.Value,
						0
					);
				}
			}
#endif
			EnsureSpawnRequestCurrent();
			SendNetTransformReliable();
		}
		finally
		{
			// A canceled or failed current request must release its temporary
			// anchor. A superseding spawn owns the anchor and restores it itself.
			if (spawnGeneration is { } generation)
			{
				if (!IsDeleted && _spawnAnchorOwnerGeneration == generation)
					Anchored = _spawnAnchorRestoreValue;
				if (_spawnAnchorOwnerGeneration == generation)
					_spawnAnchorOwnerGeneration = null;
			}
			else if (!IsDeleted)
			{
				Anchored = keepAnchored;
			}
		}

		void EnsureSpawnRequestCurrent()
		{
			if (IsDeleted || !Root.Network.IsCurrentPlayerSession(this) || (spawnGeneration.HasValue
				&& (spawnGeneration.Value != _deathRespawnGeneration
					|| !ReferenceEquals(Character, spawnCharacter)
					|| spawnCharacter is { IsDeleted: true })))
				throw new OperationCanceledException("Player spawn was superseded or its character was removed.");
		}
	}

	[ScriptMethod]
	public void Kick(string reason)
	{
		if (Root.Network.IsServer)
		{
			// Kick by server
			// A Lua reference may outlive its transport session. Never let that
			// retired Player disconnect the replacement using its old peer ID.
			if (!Root.Network.IsCurrentPlayerSession(this)) return;
			Root.Network.DisconnectPeer((int)PeerID, reason, NetworkService.DisconnectionCodeEnum.Kicked);
		}
		else if (!IsDeleted && ReferenceEquals(Root.Players.LocalPlayer, this) && Root.Network.LocalPeerID == PeerID)
		{
			// Kick themselves
			Root.Network.DisconnectSelf(reason, NetworkService.DisconnectionCodeEnum.Kicked);
		}
	}

	[ScriptMethod, Attributes.Obsolete("Use PurchasesService.OwnsItem instead")]
	public async void OwnsItem(int assetId, PTCallback callback)
	{
		bool owns;
		try
		{
			owns = await Root.Purchases.OwnsItemAsync(this, assetId);
		}
		catch
		{
			callback.Invoke(true, false);
			return;
		}
		callback.Invoke(false, owns);
	}

	[ScriptMethod]
	public void UnequipTool()
	{
		if (HoldingTool == null) return;
		Rpc(nameof(NetUnequipTool), HoldingTool.NetworkedObjectID);
	}

	[ScriptLegacyMethod("UnequipTools")]
	public void RobloxUnequipTools() => UnequipTool();

	[NetRpc(AuthorityMode.Authority, CallLocal = true, TransferMode = TransferMode.Reliable)]
	private async void NetUnequipTool(string networkID)
	{
		int requestingPeerID = RemoteSenderId;
		if (Root.Network.IsServer && requestingPeerID > 1
			&& (PeerID != requestingPeerID || !Root.Network.IsCurrentPlayerSession(this))) return;
		await CompleteToolUnequipAsync(networkID);
	}

	internal async Task CompleteToolUnequipAsync(string networkID)
	{
		if (HoldingTool is not Tool requestedTool || requestedTool.NetworkedObjectID != networkID
			|| requestedTool.Holder != this) return;
		int generation = ++_toolActionGeneration;
		NetworkedObject? netObj = await Root.WaitForNetObjectAsync(networkID);

		if (IsDeleted || generation != _toolActionGeneration || netObj is not Tool tool || tool.IsDeleted
			|| HoldingTool != tool || tool.Holder != this) return;

		Character?.SetBlendValue(CharacterModel.CharacterModelBlendEnum.ToolHoldRight, 0);
		HoldingTool = null;
		tool.Holder = null;
		// Holder.PropertyChanged is synchronous and can start a new equip.
		// Never detach that new hand link as part of the old unequip.
		if (IsDeleted || generation != _toolActionGeneration || HoldingTool != null || tool.Holder != null) return;
		InternalDetachTool();
		tool.Parent = Inventory;
		// Reparenting invokes ancestry listeners synchronously. A newer equip
		// from one of them owns the tool and must survive this old unequip.
		if (IsDeleted || generation != _toolActionGeneration || HoldingTool != null
			|| tool.Holder != null || !ReferenceEquals(tool.Parent, Inventory)) return;
		tool.InvokeUnequipped();
	}

	[ScriptMethod]
	public new void Respawn()
	{
		_ = ObserveNativeSpawnAsync();
	}

	private async Task ObserveNativeSpawnAsync()
	{
		try { await InternalSpawn(); }
		catch (OperationCanceledException) { } // A newer spawn or departure superseded this one.
		catch (Exception exception) { GD.PushError("Failed to finish player spawn warp: ", exception); }
	}

	private Task InternalSpawn()
	{
		// Spawn resets can reuse the same Character instance. Fence any pending
		// tool operation from the pre-reset life even when Character is unchanged.
		InvalidateToolActionsForCharacterReset();
		long spawnGeneration = ++_deathRespawnGeneration;
		CharacterModel? spawnCharacter = Character;
		// A manual/reset respawn can happen before the death path releases a seat.
		// Clear it without the normal seat-jump impulse before teleporting to spawn.
		if (IsSitting) Unsit(false);
		// Clear & Re-copy inventory
		if (!CopyInventory(spawnGeneration)) return Task.CompletedTask;
		ResetRobloxPlayerGuiForSpawn();

		// Apply playerdefaults
		MaxHealth = Root.PlayerDefaults.MaxHealth;
		WalkSpeed = Root.PlayerDefaults.WalkSpeed;
		SprintSpeed = Root.PlayerDefaults.SprintSpeed;
		CanMove = Root.PlayerDefaults.CanMove;
		UseStamina = Root.PlayerDefaults.UseStamina;
		Stamina = Root.PlayerDefaults.Stamina;
		MaxStamina = Root.PlayerDefaults.MaxStamina;
		StaminaRegen = Root.PlayerDefaults.StaminaRegen;
		StaminaBurn = Root.PlayerDefaults.StaminaBurn;
		JumpPower = Root.PlayerDefaults.JumpPower;
		RespawnTime = Root.PlayerDefaults.RespawnTime;
		KeepInventory = Root.PlayerDefaults.KeepInventory;
		UseHeadTurning = Root.PlayerDefaults.UseHeadTurning;
		UseBubbleChat = Root.PlayerDefaults.UseBubbleChat;
		AutoLoadAppearance = Root.PlayerDefaults.AutoLoadAppearance
			&& Root.FindChild<RobloxStarterPlayer>("StarterPlayer")?.LoadCharacterAppearance != false;
		MovementMode = Root.PlayerDefaults.MovementMode;

		if (Character is PolytorianModel ptmodel)
		{
			ptmodel.StopRagdoll();
		}
		Velocity = Vector3.Zero;

		ResetAppearance();
		CharBody3D.Velocity = Vector3.Zero;
		EndClimb();
		JustFinishedClimbing = false;
		ClimbDebounce = false;
		_canJumpWhileClimbing = true;
		Task spawnTask = WarpToSpawnPointCore(spawnGeneration, spawnCharacter);
		return FinishSpawnAfterWarpAsync(spawnTask, spawnGeneration, spawnCharacter);
	}

	private async Task FinishSpawnAfterWarpAsync(Task spawnTask, long spawnGeneration, CharacterModel? spawnCharacter)
	{
		await spawnTask;
		if (IsDeleted || spawnGeneration != _deathRespawnGeneration
			|| !ReferenceEquals(Character, spawnCharacter) || spawnCharacter is { IsDeleted: true }
			|| !Root.Network.IsCurrentPlayerSession(this))
			throw new OperationCanceledException("Player spawn was superseded or its character was removed.");
		FinishSpawn();
	}

	private void FinishSpawn()
	{
		RobloxSpawnSequence++;
		Health = MaxHealth;
		Anchored = false;
		GrantSpawnProtection();
		Rpc(nameof(NetRespawned));
	}

	private void GrantSpawnProtection()
	{
		if (_spawnProtectionDuration <= 0 || !float.IsFinite(_spawnProtectionDuration)
			|| !Root.IsLegacyWorld || !Root.Network.IsServer || Character == null)
			return;

		RobloxForceField? forceField = Instance.NewStatic("RobloxForceField", Character, Root) as RobloxForceField;
		if (forceField == null) return;
		forceField.RobloxSourceClass = "ForceField";
		forceField.Name = "SpawnProtection";
		forceField.Destroy(_spawnProtectionDuration);
	}
	internal long RobloxSpawnSequence { get; private set; }
    private readonly HashSet<Instance> _robloxStarterGuiCopies = [];

	private void ResetRobloxPlayerGuiForSpawn()
	{
		if (!Root.IsLegacyWorld || !Root.Network.IsServer) return;
		Folder? playerGui = FindChild<Folder>("PlayerGui");
		if (playerGui == null) return;
		Instance? starterGui = Root.GetDescendants().FirstOrDefault(instance =>
			string.Equals(instance.RobloxSourceClass, "StarterGui", StringComparison.OrdinalIgnoreCase));
		if (starterGui == null) return;

        _robloxStarterGuiCopies.RemoveWhere(copy => copy.IsDeleted || copy.Parent != playerGui);

        HashSet<string> templateSourcePaths = new(starterGui.GetChildren()
            .Select(template => template.RobloxSourcePath)
            .Where(path => !string.IsNullOrWhiteSpace(path)), StringComparer.Ordinal);
        foreach (Instance existing in playerGui.GetChildren())
        {
            bool? resets = ResetsOnSpawn(existing);
            // Standalone LocalScripts and folders cloned from StarterGui have
            // no ResetOnSpawn property. They still belong to this spawn: keeping
            // them leaves old closures alive when their screen GUIs are replaced.
            bool ownedTemplate = _robloxStarterGuiCopies.Contains(existing)
                || !string.IsNullOrWhiteSpace(existing.RobloxSourcePath)
                    && templateSourcePaths.Contains(existing.RobloxSourcePath);
            if (resets == true || resets == null && ownedTemplate)
            {
                _robloxStarterGuiCopies.Remove(existing);
                existing.Delete();
            }
        }

		HashSet<string> presentSourcePaths = new(StringComparer.Ordinal);
		HashSet<string> presentNames = new(StringComparer.Ordinal);
		foreach (Instance existing in playerGui.Children)
		{
			if (!string.IsNullOrWhiteSpace(existing.RobloxSourcePath))
				presentSourcePaths.Add(existing.RobloxSourcePath);
			presentNames.Add(existing.Name);
		}

		foreach (Instance template in starterGui.GetChildren())
		{
			bool persistent = ResetsOnSpawn(template) == false;
			bool hasSourcePath = !string.IsNullOrWhiteSpace(template.RobloxSourcePath);
			bool alreadyPresent = persistent && (hasSourcePath
				? presentSourcePaths.Contains(template.RobloxSourcePath)
				: presentNames.Contains(template.Name));
			if (alreadyPresent) continue;
			NetworkedObject clone = template.Clone();
			if (clone is Instance instance)
			{
				instance.Parent = playerGui;
                _robloxStarterGuiCopies.Add(instance);
				if (hasSourcePath) presentSourcePaths.Add(template.RobloxSourcePath);
				else presentNames.Add(template.Name);
			}
		}
	}

	private static bool? ResetsOnSpawn(Instance instance) => instance switch
	{
		RobloxScreenGui screen => screen.ResetOnSpawn,
		GUI3D { RobloxSourceClass: "SurfaceGui" or "BillboardGui" } worldGui => worldGui.ResetOnSpawn,
		_ => null,
	};

	private readonly Dictionary<Instance, WeakReference<Instance>> _starterInventoryCopies = new(ReferenceEqualityComparer.Instance);

	private bool CopyInventory(long spawnGeneration)
	{
		// Only allow this operation in server
		if (!Root.Network.IsServer) return true;
		bool Current() => !IsDeleted && spawnGeneration == _deathRespawnGeneration;
		if (!Current()) return false;
		Instance[] templates = Root.PlayerDefaults.Inventory?.GetChildren() ?? [];
		var currentTemplates = new HashSet<Instance>(templates, ReferenceEqualityComparer.Instance);
		foreach (var template in _starterInventoryCopies.Keys.ToArray())
			if (template.IsDeleted || !currentTemplates.Contains(template)) _starterInventoryCopies.Remove(template);

		if (!KeepInventory)
		{
			_starterInventoryCopies.Clear();
			foreach (Instance item in Inventory.GetChildren())
			{
				item.Delete();
				if (!Current()) return false;
			}
		}

		foreach (Instance item in templates)
		{
			if (!Current()) return false;
			// Deduplicate a starter template's surviving copy, not its Name.
			// Roblox permits different tools with the same authored name.
			if (KeepInventory && _starterInventoryCopies.TryGetValue(item, out var weak)
				&& weak.TryGetTarget(out var kept) && !kept.IsDeleted
				&& (ReferenceEquals(kept.Parent, Inventory) || kept is Tool tool && ReferenceEquals(tool.Holder, this))) continue;
			NetworkedObject clone = item.Clone();
			if (clone is Instance copy)
			{
				if (!Current())
				{
					if (copy.Parent == null && !copy.IsDeleted) copy.Delete();
					return false;
				}
				_starterInventoryCopies[item] = new(copy);
				copy.Parent = Inventory;
				if (!Current()) return false;
			}
		}
		return Current();
	}

	[NetRpc(AuthorityMode.Authority, CallLocal = true, TransferMode = TransferMode.Reliable)]
	private void NetRespawned()
	{
		// InternalSpawn resets the server controller; native owners must reset
		// their controller too before resuming simulation at the new spawn pose.
		Velocity = Vector3.Zero;
		CharBody3D.Velocity = Vector3.Zero;
		Respawned?.Invoke();

		OverrideCanCollide = false;
		UpdateCollision();
		IsDead = false;
	}

	[ScriptMethod]
	public void ResetAppearance()
	{
		ClearAppearance();
		if (AutoLoadAppearance)
		{
			if (Root.Entry != null && Root.Entry.IsSoloTest)
			{
				LoadAppearance(1144);
			}
			else
			{
				LoadAppearance(UserID);
			}
		}
	}

	internal override bool TransformNetworkCheck(TransformPayloadDto newTransform)
	{
		return RobloxMovementGuard.IsSane(GetLocalTransform().Origin, newTransform.Position, LastVelocity + ExternalVelocity);
	}

	internal void AdminKick()
	{
		RpcId(1, nameof(NetAdminKick));
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetAdminKick()
	{
		var sender = Root.Players.GetPlayerFromPeerID(RemoteSenderId);

		if (sender == null) return; // Sender doesn't exist ?

		// If is creator or is admin
		if (sender.IsCreator || sender.IsAdmin)
		{
			Kick("You have been kicked by game administrator.");
		}
	}

	[ScriptEnum]
	public enum PlayerMovementModeEnum
	{
		Default,
		Scripted
	}

	[ScriptEnum]
	public enum PlayerRotationModeEnum
	{
		Automatic, // Default value (works how it did before), automatically switches between rotating to movement or facing camera when Ctrl Locked or in First Person
		CameraLocked,
		Movement,
		MovementCtrlLockOnly // separate version that still locks in First Person, will only rotate to movement when Ctrl Locked
	}
}
