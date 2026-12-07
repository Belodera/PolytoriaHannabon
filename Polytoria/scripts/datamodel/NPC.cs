// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Godot.Collections;
using System.Runtime.ExceptionServices;
using Polytoria.Attributes;
using Polytoria.Client;
using Polytoria.Networking;
using Polytoria.Scripting;
using Polytoria.Shared;
using Polytoria.Utils;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class NPC : Physical
{
	private const float CoyoteTime = 0.15f;
	private const float NavigationDistance = 2.25f;
	public const float BodyRotateLerp = 10f;
	private const float StepHeight = 1.5f;
	private const float ShortFallAnimationThreshold = 0.3f;
	private Tool? _holdingTool;
	private Seat? _sittingIn;
	private Weld? _seatWeld;
	private CharacterModel? _sitPoseModel;
	private readonly System.Collections.Generic.HashSet<PhysicsBody3D> _seatCollisionBodies = [];

	private void ClearSeatCollisionExceptions()
	{
		foreach (var body in _seatCollisionBodies)
			if (GodotObject.IsInstanceValid(body) && GodotObject.IsInstanceValid(CharBody3D))
			{
				CharBody3D.RemoveCollisionExceptionWith(body);
				body.RemoveCollisionExceptionWith(CharBody3D);
			}
		_seatCollisionBodies.Clear();
	}

	private void ApplySeatCollisionExceptions(Seat seat)
	{
		ClearSeatCollisionExceptions();
		var visited = new System.Collections.Generic.HashSet<Physical>();
		var pending = new System.Collections.Generic.Queue<Physical>();
		pending.Enqueue(seat);
		while (pending.TryDequeue(out var part) && visited.Count < 128)
		{
			if (part.IsDeleted || !visited.Add(part)) continue;
			var body = VehicleWeldAssembly.ResolveBody(part);
			if (GodotObject.IsInstanceValid(body) && body != CharBody3D && _seatCollisionBodies.Add(body))
			{
				CharBody3D.AddCollisionExceptionWith(body);
				body.AddCollisionExceptionWith(CharBody3D);
			}
			foreach (var weld in Weld.GetWeldsFor(part))
			{
				if (!weld.Enabled) continue;
				if ((weld.Part0 == part ? weld.Part1 : weld.Part0) is Physical other)
					pending.Enqueue(other);
			}
		}
	}

	private void BeginAirborneTracking()
	{
		_airborneStartPosition = GetGlobalPosition();
		_hasAirborneStartPosition = true;
	}

	private CharacterModel? _character;
	private System.Action? _characterDestroyingHandler;
	private CharacterModel? _characterRemovalNotifying;
	private long _characterTransitionGeneration;
	private int _characterRemovalDepth;
	internal long CharacterLifecycleGeneration => _characterTransitionGeneration;
	private Dynamic? _moveTarget;

	public CharacterBody3D CharBody3D = null!;
	public const float ForwardRaycastRange = 1;
	public const float StairForwardRaycastRange = 4;
	public const float NameTagHeightMinus = 3f;
	private Vector3 _vertical = Vector3.Up;
	private Vector3 _airborneStartPosition;
	private bool _hasAirborneStartPosition;
	private Vector3 _seatOffset = new(0, 1.7f, 0);
	private float _health = 100;
	private RemoteTransform3D? _toolRemoteTransform;
	private int _sitRequestGeneration;
	protected int _toolActionGeneration;
	private BrowserInventoryEquip? _browserInventoryEquip;
	private float _maxHealth = 100;
	private float _jumpPower = 36;
	private float _walkSpeed = 16;
	private string _displayName = "";
	protected RayCast3D FootFwdRaycast = null!;
	private Sound? _jumpSound;
	private bool _lastOnFloorState = false;
	private float _timeSinceGrounded = 0f;
	private bool _coyoteUsed = false;
	private Node3D? _navAgentContainer;
	private NavigationAgent3D? _navAgent;

	private Vector3 _nametagOffset = Vector3.Zero;
	private Vector3 _fixedNametagOffset = new(0, 3, 0);
	private float _nametagVisibleRadius = 40;
	private bool _useNametag = true;
	private Nametag _nametag = null!;

	// Pending properties to apply to character
	private Color? _pendingHeadColor;
	private Color? _pendingTorsoColor;
	private Color? _pendingLeftArmColor;
	private Color? _pendingRightArmColor;
	private Color? _pendingLeftLegColor;
	private Color? _pendingRightLegColor;
	private int? _pendingFaceID;

	protected override float PositionSyncThreshold => 0.1f;
	protected override float RotationSyncThreshold => 1f;

	[Editable, ScriptProperty, SyncVar(Unreliable = true, AllowAuthorWrite = true)]
	public override Vector3 Velocity
	{
		get
		{
			return CharacterVelocity;
		}
		set
		{
			value = LimitOwnVelocity(value);
			if (this is Player plr)
			{
				plr.LastVelocity = value;
				plr.ExternalVelocity = value;
			}

			CharacterVelocity = value;

			OnPropertyChanged();
		}
	}

	internal void ApplyInternalVelocity(Vector3 velocity)
	{
		UpdateVelocityInternal(velocity);
		CharacterVelocity = velocity;
		OnPropertyChanged(nameof(Velocity));
	}

	internal Vector3 LimitOwnVelocity(Vector3 velocity)
	{
		float horizontal = Mathf.Max(WalkSpeed, this is Player player ? player.SprintSpeed : 0f);
		float fallLimit = Root?.IsRobloxCompatibilityWorld == true
			? HannabonCharacterPhysics.MaximumCompatibilityFallSpeed
			: Mathf.Max(HannabonCharacterPhysics.MaximumCharacterVerticalSpeed, JumpPower);
		return HannabonCharacterPhysics.LimitCharacterVelocity(velocity, Vertical, horizontal, JumpPower, fallLimit);
	}


	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Apply them to Character"), CloneIgnore]
	public Color HeadColor
	{
		get => (Character is PolytorianModel polytorian) ? polytorian.HeadColor : _pendingHeadColor ?? new Color();
		set
		{
			if (Character is PolytorianModel polytorian)
			{
				polytorian.HeadColor = value;
				_pendingHeadColor = null;
			}
			else
			{
				_pendingHeadColor = value;
			}
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Apply them to Character instead"), CloneIgnore]
	public Color TorsoColor
	{
		get => (Character is PolytorianModel polytorian) ? polytorian.TorsoColor : _pendingTorsoColor ?? new Color();
		set
		{
			if (Character is PolytorianModel polytorian)
			{
				polytorian.TorsoColor = value;
				_pendingTorsoColor = null;
			}
			else
			{
				_pendingTorsoColor = value;
			}
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Apply them to Character instead"), CloneIgnore]
	public Color LeftArmColor
	{
		get => (Character is PolytorianModel polytorian) ? polytorian.LeftArmColor : _pendingLeftArmColor ?? new Color();
		set
		{
			if (Character is PolytorianModel polytorian)
			{
				polytorian.LeftArmColor = value;
				_pendingLeftArmColor = null;
			}
			else
			{
				_pendingLeftArmColor = value;
			}
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Apply them to Character instead"), CloneIgnore]
	public Color RightArmColor
	{
		get => (Character is PolytorianModel polytorian) ? polytorian.RightArmColor : _pendingRightArmColor ?? new Color();
		set
		{
			if (Character is PolytorianModel polytorian)
			{
				polytorian.RightArmColor = value;
				_pendingRightArmColor = null;
			}
			else
			{
				_pendingRightArmColor = value;
			}
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Apply them to Character instead"), CloneIgnore]
	public Color LeftLegColor
	{
		get => (Character is PolytorianModel polytorian) ? polytorian.LeftLegColor : _pendingLeftLegColor ?? new Color();
		set
		{
			if (Character is PolytorianModel polytorian)
			{
				polytorian.LeftLegColor = value;
				_pendingLeftLegColor = null;
			}
			else
			{
				_pendingLeftLegColor = value;
			}
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Apply them to Character instead"), CloneIgnore]
	public Color RightLegColor
	{
		get => (Character is PolytorianModel polytorian) ? polytorian.RightLegColor : _pendingRightLegColor ?? new Color();
		set
		{
			if (Character is PolytorianModel polytorian)
			{
				polytorian.RightLegColor = value;
				_pendingRightLegColor = null;
			}
			else
			{
				_pendingRightLegColor = value;
			}
		}
	}

	[Editable, ScriptProperty, NoSync, Attributes.Obsolete("Apply them to Character instead"), CloneIgnore]
	public int FaceID
	{
		get => (Character is PolytorianModel polytorian) ? polytorian.FaceID : _pendingFaceID ?? 0;
		set
		{
			if (Character is PolytorianModel polytorian)
			{
				polytorian.FaceID = value;
				_pendingFaceID = null;
			}
			else
			{
				_pendingFaceID = value;
			}
		}
	}

	[Editable, ScriptProperty]
	public Vector3 SeatOffset
	{
		get => _seatOffset;
		set
		{
			_seatOffset = HannabonCharacterPhysics.FiniteVectorOr(value, _seatOffset);
			if (_seatWeld is { IsDeleted: false } seatWeld)
				seatWeld.C0 = new Transform3D(Basis.Identity, _seatOffset);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, SyncVar(ServerOnly = true)]
	public float Health
	{
		get => _health;
		set
		{
			if (!float.IsFinite(value)) return;
			if (this is Player plr && !plr.IsReady) return;
			float oldHealth = _health;
			_health = value;
			if (_health <= 0 && !IsDead)
			{
				TriggerNPCDead();
			}
			OnPropertyChanged();
			if (_health != oldHealth)
			{
				HealthChanged.Invoke(_health, oldHealth);
			}
		}
	}

	[Editable, ScriptProperty, SyncVar(ServerOnly = true)]
	public float MaxHealth
	{
		get => _maxHealth;
		set
		{
			_maxHealth = HannabonCharacterPhysics.NonNegativeFinite(value, _maxHealth);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float JumpPower
	{
		get => _jumpPower;
		set
		{
			_jumpPower = HannabonCharacterPhysics.NonNegativeFinite(value, _jumpPower);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float WalkSpeed
	{
		get => _walkSpeed;
		set
		{
			_walkSpeed = HannabonCharacterPhysics.NonNegativeFinite(value, _walkSpeed);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool UseNametag
	{
		get => _useNametag;
		set
		{
			_useNametag = value;
			_nametag?.UpdateNameTag();
			OnPropertyChanged();
		}
	}


	[Editable, ScriptProperty]
	public Vector3 NametagOffset
	{
		get => _nametagOffset;
		set
		{
			_nametagOffset = value;
			RecalculateNametagOffset();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float NametagVisibleRadius
	{
		get => _nametagVisibleRadius;
		set
		{
			_nametagVisibleRadius = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public string DisplayName
	{
		get => this is Player && string.IsNullOrWhiteSpace(_displayName) ? Name : _displayName;
		set
		{
			_displayName = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Sound? JumpSound
	{
		get => _jumpSound;
		set
		{
			_jumpSound = value;
			OnPropertyChanged();
		}
	}

	[SyncVar, ScriptProperty]
	public bool IsSitting { get; internal set; } = false;
	internal bool RobloxPlatformStand { get; set; }
	internal bool RobloxJumpingEnabled { get; set; } = true;
	internal bool RobloxClimbingEnabled { get; set; } = true;
	internal bool RobloxSwimmingEnabled { get; set; } = true;
	internal bool RobloxSwimming { get; set; }

	[SyncVar, ScriptProperty]
	public bool IsDead { get; internal set; } = false;

	[SyncVar, ScriptProperty]
	public Tool? HoldingTool
	{
		get
		{
			if (_holdingTool != null && _holdingTool.IsDeleted)
			{
				_holdingTool = null;
			}
			return _holdingTool;
		}
		internal set => _holdingTool = value;
	}

	[SyncVar, ScriptProperty]
	public Seat? SittingIn
	{
		get
		{
			if (_sittingIn != null && _sittingIn.IsDeleted)
			{
				_sittingIn = null;
			}
			return _sittingIn;
		}
		internal set { if (ReferenceEquals(_sittingIn, value)) return; _sittingIn = value; OnPropertyChanged(); }
	}

	[Editable, ScriptProperty, SyncVar]
	public CharacterModel? Character
	{
		get
		{
			if (_character != null && _character.IsDeleted)
			{
				Character = null;
			}
			return _character;
		}
		internal set
		{
			if (_character == value) return;
			long transition = ++_characterTransitionGeneration;
			// Pending equip/unequip/drop work and the attachment continuation are
			// scoped to the character that existed when they started. Invalidate
			// before CharacterRemoving handlers can race an outstanding network
			// object wait; invalidate again after those handlers so work they start
			// for the retiring character cannot cross into CharacterAdded.
			_toolActionGeneration++;
			if (IsSitting && _sitPoseModel is { IsDeleted: false } oldSitPose)
				oldSitPose.SetBlendValue(CharacterModel.CharacterModelBlendEnum.Sitting, 0);
			_sitPoseModel = null;
			if (_character != null && !ReferenceEquals(_characterRemovalNotifying, _character))
			{
				CharacterModel removing = _character;
				_characterRemovalNotifying = removing;
				_characterRemovalDepth++;
				try { CharacterRemoving.Invoke(removing); }
				finally
				{
					_characterRemovalDepth--;
					if (ReferenceEquals(_characterRemovalNotifying, removing)) _characterRemovalNotifying = null;
				}
			}
			// CharacterRemoving is synchronous and can itself replace Character.
			// The innermost/latest assignment owns the transition; an outer setter
			// must not overwrite it when that callback returns.
			if (IsDeleted || value is { IsDeleted: true } || transition != _characterTransitionGeneration) return;
			_toolActionGeneration++;
			ClearCharacterDestroyingWatch();
			_character = value;
			if (this is Player) Part.RememberActualPlayerDisplayCharacter(value);
			if (value != null)
			{
				CharacterModel watched = value;
				_characterDestroyingHandler = () =>
				{
					if (!IsDeleted && ReferenceEquals(_character, watched)) Character = null;
				};
				watched.Destroying.Connect(_characterDestroyingHandler);
			}
			OnPropertyChanged(nameof(Character));
			if (IsDeleted || value is { IsDeleted: true } || transition != _characterTransitionGeneration) return;
			if (value != null)
			{
				CharacterAdded.Invoke(value);
				if (IsDeleted || value.IsDeleted || transition != _characterTransitionGeneration) return;
				if (IsSitting) ApplySitPose();
			}
		}
	}

	private void ClearCharacterDestroyingWatch()
	{
		if (_character != null && _characterDestroyingHandler != null)
			_character.Destroying.Disconnect(_characterDestroyingHandler);
		_characterDestroyingHandler = null;
	}

	[ScriptProperty] public PTSignal<CharacterModel> CharacterAdded { get; private set; } = new();
	[ScriptProperty] public PTSignal<CharacterModel> CharacterRemoving { get; private set; } = new();

	[Editable, ScriptProperty, SyncVar]
	public Vector3 Vertical
	{
		get => _vertical;
		set
		{
			if (!value.IsFinite() || !float.IsFinite(value.LengthSquared()) || value.LengthSquared() < 0.000001f) return;
			_vertical = value.Normalized();
			CharBody3D.UpDirection = _vertical;
			OnPropertyChanged();
		}
	}

	[SyncVar, ScriptProperty]
	public Dynamic? MoveTarget
	{
		get
		{
			if (_moveTarget != null && _moveTarget.IsDeleted)
			{
				_moveTarget = null;
			}
			return _moveTarget;
		}
		set => _moveTarget = value;
	}

	[ScriptProperty, ScriptLegacyProperty("Grounded")]
	public bool IsOnGround => CharBody3D.IsOnFloor();

	[ScriptProperty]
	public bool IsOnCeiling => CharBody3D.IsOnCeiling();

	[ScriptProperty] public float NavDestinationDistance => _navAgent == null ? Mathf.Inf : _navAgent.DistanceToTarget();

	[ScriptProperty]
	public bool NavDestinationReached { get; private set; } = false;

	[ScriptProperty] public bool NavDestinationValid => _navAgent != null && _navAgent.IsTargetReachable();

	public Vector3 CharacterVelocity = Vector3.Zero;

	[ScriptProperty]
	public PTSignal Died { get; private set; } = new();

	[ScriptProperty]
	public PTSignal<float, float> HealthChanged { get; private set; } = new();

	[ScriptProperty]
	public PTSignal Jumped { get; private set; } = new();

	[ScriptProperty]
	public PTSignal LeftGround { get; private set; } = new();

	[ScriptProperty]
	public PTSignal<Seat> Seated { get; private set; } = new();

	[ScriptProperty]
	public PTSignal<Seat> Unseated { get; private set; } = new();

	[ScriptProperty]
	public PTSignal Landed { get; private set; } = new();

	[ScriptProperty]
	public PTSignal NavFinished { get; private set; } = new();

	public override Node CreateGDNode()
	{
		return new CharacterBody3D() { FloorMaxAngle = Mathf.DegToRad(80f) };
	}

	public override void InitGDNode()
	{
		CharBody3D = (CharacterBody3D)GDNode;
		base.InitGDNode();
	}

	public override void Init()
	{
		base.Init();
		EnsureTouchArea();
		OverridePhysicsProcess = true;

		// Create nametag
		_nametag = new()
		{
			Target = this
		};
		GDNode3D.AddChild(_nametag);
		ExcludeFromBounds(_nametag);

		FootFwdRaycast = new();
		GDNode3D.AddChild(FootFwdRaycast, false, Node.InternalMode.Front);
		FootFwdRaycast.Position = new Vector3(0, -3, 0);
		FootFwdRaycast.TargetPosition = new Vector3(0, 0, ForwardRaycastRange);

		ChildAdded.Connect(OnChildAdded);
		ChildRemoved.Connect(OnChildRemoved);

		RecalculateNametagOffset();

		// Force these to always be on
		SetProcess(true);
		SetPhysicsProcess(true);
	}

	public override void InitOverrides()
	{
		Anchored = false;
	}

	public override void PreDelete()
	{
		List<Exception>? cleanupFailures = null;
		void Cleanup(Action action)
		{
			try { action(); }
			catch (Exception error) { (cleanupFailures ??= []).Add(error); }
		}

		Cleanup(ClearCharacterDestroyingWatch);
		if (IsSitting) Cleanup(() => Unsit(false));
		Cleanup(ReleaseSeatWeld);
		Cleanup(ClearSeatCollisionExceptions);
		Cleanup(() => ChildAdded.Disconnect(OnChildAdded));
		Cleanup(() => ChildRemoved.Disconnect(OnChildRemoved));
		NavigationAgent3D? navAgent = _navAgent;
		_navAgent = null;
		if (navAgent != null && GodotObject.IsInstanceValid(navAgent))
			Cleanup(() => navAgent.NavigationFinished -= OnNavFinished);
		Cleanup(base.PreDelete);
		if (cleanupFailures is { Count: 1 }) ExceptionDispatchInfo.Capture(cleanupFailures[0]).Throw();
		if (cleanupFailures is { Count: > 1 }) throw new AggregateException("NPC teardown failed.", cleanupFailures);
	}

	private void OnChildAdded(Instance n)
	{
		if (n is Tool t)
		{
			InternalAttachTool(t);
		}
	}

	private void OnChildRemoved(Instance n)
	{
		if (n is Tool && ReferenceEquals(n, HoldingTool))
		{
			InternalDetachTool();
		}
	}

	public override void Ready()
	{
		if (Root.IsLegacyWorld && Character == null && !PendingProps.Contains(nameof(Character)))
		{
			// Create default character on legacy world. If character is not set
			Root.Insert.InitializeDefaultNPC(this);

			if (Character is PolytorianModel polytorian)
			{
				if (_pendingHeadColor.HasValue)
				{
					polytorian.HeadColor = _pendingHeadColor.Value;
					_pendingHeadColor = null;
				}
				if (_pendingTorsoColor.HasValue)
				{
					polytorian.TorsoColor = _pendingTorsoColor.Value;
					_pendingTorsoColor = null;
				}
				if (_pendingLeftArmColor.HasValue)
				{
					polytorian.LeftArmColor = _pendingLeftArmColor.Value;
					_pendingLeftArmColor = null;
				}
				if (_pendingRightArmColor.HasValue)
				{
					polytorian.RightArmColor = _pendingRightArmColor.Value;
					_pendingRightArmColor = null;
				}
				if (_pendingLeftLegColor.HasValue)
				{
					polytorian.LeftLegColor = _pendingLeftLegColor.Value;
					_pendingLeftLegColor = null;
				}
				if (_pendingRightLegColor.HasValue)
				{
					polytorian.RightLegColor = _pendingRightLegColor.Value;
					_pendingRightLegColor = null;
				}
				if (_pendingFaceID.HasValue)
				{
					polytorian.FaceID = _pendingFaceID.Value;
					_pendingFaceID = null;
				}
			}
		}

		if (IsSitting && SittingIn != null)
		{
			InternalSit(SittingIn);
		}

		if (HoldingTool != null)
		{
			InternalAttachTool(HoldingTool);
		}

		RecalculateNametagOffset();
		base.Ready();
	}

#if CREATOR
	public override void CreatorInserted()
	{
		Root.Insert.InitializeDefaultNPC(this);
		base.CreatorInserted();
	}
#endif

	private void RecalculateNametagOffset()
	{
		if (!_nametag.IsInsideTree()) { return; }
		_nametag.Position = NametagOffset + _fixedNametagOffset;
	}

	private static Vector3 SetAxisOf(Vector3 v, Vector3 axis, float value)
	{
		return v.Slide(axis) + value * axis;
	}

	public override void PhysicsProcess(double delta)
	{
		base.PhysicsProcess(delta);

		if (Root == null) return;
		if (Anchored || IsHidden) return;
		if (!Root.IsLoaded) return;

		// Only enable physics in client mode
		if (Root.SessionType != World.SessionTypeEnum.Client) return;

		// Kill player if fall off the map
		if (Position.Y < Root.Environment.PartDestroyHeight)
		{
			Kill();
		}

		if (IsSitting)
		{
			if (SittingIn == null && CharBody3D != null)
			{
				Vector3 velocity = CharacterVelocity.Project(Vertical);
				if (!CharBody3D.IsOnFloor()) velocity += Vertical * (Root.Environment.Gravity.Dot(Vertical) * (float)delta);
				else if (velocity.Dot(Vertical) < 0) velocity = Vector3.Zero;
				CharBody3D.Velocity = LimitOwnVelocity(velocity);
				CharBody3D.MoveAndSlide();
				CharacterVelocity = CharBody3D.Velocity;
				ApplyInternalVelocity(CharacterVelocity);
				ApplySitPose();
				return;
			}
			if (!Root.Network.IsServer && SittingIn != null)
			{
				if (!OverrideNetworkTransform)
				{
					InternalSit(SittingIn);
				}
				else
				{
					ApplySitPose();
				}

				Velocity = Vector3.Zero;
				Position = SittingIn.Position + SittingIn.GDNode3D.GlobalBasis.Orthonormalized() * SeatOffset;
				if (SittingIn.SitDirectionLocked)
				{
					Quaternion = SittingIn.Quaternion;
				}
				else
				{
					Quaternion = new Quaternion(Up, SittingIn.Up) * Quaternion;
				}
				Character?.PlayIdle();
			}
			return;
		}

		if (this is Player plr)
		{
			if (!plr.IsLocal)
			{
				return;
			}
			if (plr.MovementMode == Player.PlayerMovementModeEnum.Scripted)
			{
				return;
			}
		}

		if (Root.Network.LocalPeerID != NetworkAuthority && ExistInNetwork) return;

		if (CharBody3D != null)
		{
			bool isOnFloor = CharBody3D.IsOnFloor();
			if (!isOnFloor && !_hasAirborneStartPosition)
				BeginAirborneTracking();

			if (isOnFloor)
			{
				_timeSinceGrounded = 0f;
			}
			else
			{
				_timeSinceGrounded += (float)delta;
			}

			bool isOnCeiling = CharBody3D.IsOnCeiling();
			bool playerNPCOverride = this is Player p && !p.CanMove;

			CharacterModel.CharacterModelStateEnum finalState = CharacterModel.CharacterModelStateEnum.Idle;
			Vector3? walkTarget = null;
			float animSpeed = 1;

			if (!RobloxPlatformStand && MoveTarget != null)
			{
				walkTarget = MoveTarget.GetGlobalPosition();
			}

			if (!RobloxPlatformStand && _navAgent != null)
			{
				// Adjust Nav agent position in-case of unstable vertical changes
				_navAgentContainer?.Position = isOnFloor ? NavigationServer3D.MapGetClosestPoint(Root.World3D.NavigationMap, GetGlobalPosition()) : GetGlobalPosition();
				walkTarget = _navAgent.GetNextPathPosition();
			}

			if (walkTarget.HasValue)
			{
				Vector3 dir = (walkTarget.Value - GetGlobalPosition()).Slide(Vertical).Normalized();
				CharacterVelocity = (dir * WalkSpeed).Slide(Vertical) + CharacterVelocity.Project(Vertical);
				// Apply rotation by move direction
				Vector3 a = new Quaternion(Up, Vertical) * Forward;
				float angle = Mathf.Asin(Mathf.Clamp(a.Cross(dir).Dot(Vertical), -1.0f, 1.0f));
				if (a.Dot(dir) < 0) angle = Mathf.Pi - angle;
				if (angle > Mathf.Pi) angle -= Mathf.Tau;
				Quaternion = new Quaternion(Vertical, angle * MathUtils.ExpDecay((float)delta, BodyRotateLerp)) * Quaternion;

				float distanceToTarget = GetGlobalPosition().DistanceTo(walkTarget.Value);

				if (distanceToTarget > 0.5f)
				{
					finalState = CharacterModel.CharacterModelStateEnum.Walking;
					animSpeed = WalkSpeed / 8;
					TryStepUp();
				}
			}
			else if (this is not Player || playerNPCOverride)
			{
				CharacterVelocity = CharacterVelocity.Project(Vertical);
			}

			if (!isOnFloor && ShouldPlayAirborneAnimation)
			{
				finalState = CharacterModel.CharacterModelStateEnum.Jumping;
			}

			if (this is not Player || playerNPCOverride)
			{
				Character?.SetState(finalState);
				Character?.SetAnimSpeed(animSpeed);
			}

			// Apply gravity
			if (!isOnFloor)
			{
				CharacterVelocity += Vertical * (Root.Environment.Gravity.Dot(Vertical) * (float)delta);
			}
			else if (isOnFloor && CharacterVelocity.Dot(Vertical) < 0)
			{
				// Cancel downward velocity when on floor
				CharacterVelocity = CharacterVelocity.Slide(Vertical);
			}

			// Prevent sticking
			if (isOnCeiling && CharacterVelocity.Dot(Vertical) > 0)
			{
				CharacterVelocity = CharacterVelocity.Slide(Vertical);
			}
			CharacterVelocity = LimitOwnVelocity(CharacterVelocity);

			UpdateVelocityInternal(CharacterVelocity);
			if (this is not Player)
			{
				CharBody3D.Velocity = Velocity;
				CharBody3D.MoveAndSlide();
				CharacterVelocity = LimitOwnVelocity(CharBody3D.Velocity);
				CharBody3D.Velocity = CharacterVelocity;
				UpdateVelocityInternal(CharacterVelocity);
			}

			if (isOnFloor != _lastOnFloorState)
			{
				_lastOnFloorState = isOnFloor;

				// On floor change
				if (isOnFloor)
				{
					_hasAirborneStartPosition = false;
					_coyoteUsed = false;
					Landed.Invoke();
				}
				else
				{
					if (!_hasAirborneStartPosition) BeginAirborneTracking();
					LeftGround.Invoke();
				}
			}
		}
	}

	internal void TrackAuthoritativeGroundState(double delta)
	{
		if (CharBody3D == null) return;
		bool isOnFloor = CharBody3D.IsOnFloor();
		if (!isOnFloor && !_hasAirborneStartPosition)
			BeginAirborneTracking();
		_timeSinceGrounded = isOnFloor ? 0f : _timeSinceGrounded + (float)delta;
		if (isOnFloor == _lastOnFloorState) return;
		_lastOnFloorState = isOnFloor;
		if (isOnFloor)
		{
			_hasAirborneStartPosition = false;
			_coyoteUsed = false;
			Landed.Invoke();
		}
		else
		{
			if (!_hasAirborneStartPosition) BeginAirborneTracking();
			LeftGround.Invoke();
		}
	}

	internal float AirborneVerticalDisplacement => _hasAirborneStartPosition
		? (GetGlobalPosition() - _airborneStartPosition).Dot(Vertical)
		: 0f;

	internal bool ShouldPlayAirborneAnimation
	{
		get
		{
			float verticalSpeed = CharacterVelocity.Dot(Vertical);
			float displacement = AirborneVerticalDisplacement;
			return verticalSpeed > 0.1f || displacement > 0.1f
				|| displacement < -ShortFallAnimationThreshold;
		}
	}

	[ScriptMethod]
	public void Move(Vector3 velo)
	{
		CharacterVelocity = LimitOwnVelocity(velo);
		UpdateVelocityInternal(CharacterVelocity);
		CharBody3D.Velocity = Velocity;
		CharBody3D.MoveAndSlide();
		CharacterVelocity = LimitOwnVelocity(CharBody3D.Velocity);
		CharBody3D.Velocity = CharacterVelocity;
		UpdateVelocityInternal(CharacterVelocity);
	}

	[ScriptMethod]
	public void Kill()
	{
		Health = 0;
		RpcId(1, nameof(NetKill));
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetKill()
	{
		Health = 0;
	}

	private void TriggerNPCDead()
	{
		if (IsDead) return;
		if (Root.SessionType != World.SessionTypeEnum.Client) return;
		Anchored = true;
		OverrideCanCollide = true;
		OverrideCanCollideTo = false;
		Unsit(false);
		UpdateCollision();

		Character?.Animator?.StopAnimation();
		Character?.Animator?.StopOneShotAnimation();

		if (Character is PolytorianModel ptmodel)
		{
			ptmodel.StartRagdoll(Velocity);
		}
		IsDead = true;
		Died.Invoke();
	}

	[ScriptMethod]
	public bool TryStepUp() => TryStepUp(Velocity);

	internal bool HasAutoJumpObstacle(Vector3 direction, float gravity)
	{
		if (JumpPower <= 0 || gravity <= 0 || !CharBody3D.IsOnFloor() || direction.LengthSquared() < 0.01f)
			return false;
		float clearance = JumpPower * JumpPower / (2 * gravity) - 0.05f;
		if (clearance <= StepHeight) return false;
		Vector3 ahead = direction.Normalized() * 0.35f;
		Transform3D start = CharBody3D.GlobalTransform;
		using var contact = new KinematicCollision3D();
		if (!CharBody3D.TestMove(start, ahead, contact) || contact.GetNormal().Dot(Vertical) >= Mathf.Cos(CharBody3D.FloorMaxAngle))
			return false;
		Transform3D walkingStep = start;
		walkingStep.Origin += Vertical * StepHeight;
		if (!CharBody3D.TestMove(walkingStep, ahead) || CharBody3D.TestMove(start, Vertical * clearance))
			return false;
		start.Origin += Vertical * clearance;
		return !CharBody3D.TestMove(start, ahead);
	}

	internal bool TryTimedStepUp(Vector3 requestedVelocity, float movementSeconds, Vector3 movementStart)
	{
		// Timed browser commands have already spent part of their displacement
		// in MoveAndSlide. Neither a full-frame delta nor search overshoot is
		// additional motor credit. Untimed/scripted callers keep TryStepUp below.
		return CharBody3D != null && HannabonCharacterPhysics.TryTimedStepUp(CharBody3D,
			requestedVelocity, Vertical, StepHeight, movementSeconds, movementStart);
	}

	internal bool TryStepUp(Vector3 requestedVelocity)
	{
		if (CharBody3D == null)
		{
			return false;
		}

		// Imported Roblox characters use the validated capsule sweep; native
		// Polytoria NPCs keep the upstream collision-based step-up behavior.
		if (!string.IsNullOrEmpty(RobloxSourceClass))
		{
			return HannabonCharacterPhysics.TryStepUp(CharBody3D, requestedVelocity, Vertical,
				StepHeight, (float)CharBody3D.GetPhysicsProcessDeltaTime());
		}

		if (!CharBody3D.IsOnFloor())
		{
			return false;
		}

		int slideCount = CharBody3D.GetSlideCollisionCount();

		if (slideCount <= 0)
		{
			return false;
		}

		Vector3 desiredVelocity = requestedVelocity;
		Vector3 desiredXZ = desiredVelocity.Slide(Vertical);
		if (desiredXZ.LengthSquared() < 0.0001f)
		{
			return false;
		}

		float groundAltitude;
		{
			KinematicCollision3D downHit = new();
			bool hasGround = CharBody3D.TestMove(CharBody3D.GlobalTransform, Vertical * -(StepHeight + 0.05f), downHit, 0.001f, true);
			if (!hasGround)
			{
				return false;
			}

			groundAltitude = downHit.GetPosition().Dot(Vertical);
		}

		const float stepSearchOvershoot = 0.05f;

		PhysicsDirectSpaceState3D spaceState = World.Current!.World3D.DirectSpaceState;
		PhysicsRayQueryParameters3D parameters = new()
		{
			Exclude = [CharBody3D.GetRid()],
			CollideWithAreas = false,
			CollideWithBodies = true,
		};

		for (int slideIdx = 0; slideIdx < slideCount; slideIdx++)
		{
			KinematicCollision3D stepTest = CharBody3D.GetSlideCollision(slideIdx);
			int collisionCount = stepTest.GetCollisionCount();
			for (int collisionIdx = 0; collisionIdx < collisionCount; collisionIdx++)
			{
				Vector3 n = stepTest.GetNormal(collisionIdx);
				if (Mathf.Abs(n.Dot(Vertical)) >= 0.01f)
				{
					continue;
				}

				Vector3 p = stepTest.GetPosition(collisionIdx);
				if (p.Dot(Vertical) - groundAltitude >= StepHeight)
				{
					continue;
				}

				float stepHeight = p.Dot(Vertical) + StepHeight + 0.0001f;
				Vector3 stepTestDir = (-n).Slide(Vertical).Normalized() * stepSearchOvershoot;
				Vector3 origin = SetAxisOf(p, Vertical, stepHeight) + stepTestDir;
				Vector3 direction = Vertical * -StepHeight;

				parameters.From = origin;
				parameters.To = origin + direction;

				Dictionary result = spaceState.IntersectRay(parameters);

				if (result.Count == 0)
				{
					continue;
				}

				Vector3 hitPos = result["position"].AsVector3();

				Vector3 stepUpPoint = SetAxisOf(p, Vertical, hitPos.Dot(Vertical) + 0.01f) + stepTestDir;
				Vector3 stepUpPointOffset = stepUpPoint - SetAxisOf(p, Vertical, groundAltitude);

				CharBody3D.GlobalPosition += stepUpPointOffset;
				CharBody3D.Velocity = desiredVelocity;

				return true;
			}
		}

		return false;
	}

	protected virtual bool CanJumpFromClimb => false;

	[ScriptMethod]
	public virtual void Jump()
	{
		if (!RobloxJumpingEnabled) return;
		if (IsSitting)
		{
			CharacterVelocity = HannabonCharacterPhysics.SeatJumpVelocity(Vertical, JumpPower);
			Velocity = CharacterVelocity;
			Unsit(SittingIn != null);
			if (JumpSound != null && !JumpSound.Playing) JumpSound.Play();
			Jumped.Invoke();
			return;
		}

		// Floor contact is cached until MoveAndSlide. A second request in that
		// interval must not emit another takeoff or replay its animation.
		bool canJump = (CanJumpFromClimb || (!_coyoteUsed && (CharBody3D.IsOnFloor() || _timeSinceGrounded <= CoyoteTime))) && JumpPower > 0;
		bool playJumpSound = false;
		if (canJump)
		{
			_coyoteUsed = true;
			CharacterVelocity = SetAxisOf(CharacterVelocity, Vertical, JumpPower);
			playJumpSound = true;
			Jumped.Invoke();
		}
		if (IsSitting)
		{
			playJumpSound = true;
			Unsit();
		}
		if (playJumpSound && JumpSound != null && !JumpSound.Playing)
		{
			JumpSound?.Play();
		}
	}

	[ScriptMethod]
	public void Sit(Seat seat)
	{
		if (IsDead || IsDeleted || seat == null || seat.IsDeleted) return;
		Rpc(nameof(NetSit), seat.NetworkedObjectID);
	}

	internal void SetFreeSitting()
	{
		if (IsDead || IsDeleted || IsSitting) return;
		IsSitting = true;
		CharacterVelocity = CharacterVelocity.Project(Vertical);
		ApplySitPose();
	}

	[ScriptMethod]
	public void Unsit(bool addForce = true)
	{
		bool wasSitting = IsSitting;
		Seat? seat = SittingIn;
		Rpc(nameof(NetJumpFromSeat));
		if (!wasSitting) return;

		// Reset rotation
		Quaternion = new Quaternion(Up, Vertical) * Quaternion;

		if (addForce)
		{
			Position += seat is { IsDeleted: false }
				? HannabonCharacterPhysics.SeatExitDisplacement(seat.GDNode3D.GlobalBasis, SeatOffset)
				: Vertical * SeatOffset.Length() * 2;
		}
	}

	internal bool TryBrowserSeatExit(bool jump)
	{
		if (!IsSitting || SittingIn is not Seat seat || seat.IsDeleted
			|| !GodotObject.IsInstanceValid(CharBody3D) || !CharBody3D.IsInsideTree()) return false;
		var shapes = CollisionShapes.Where(shape => GodotObject.IsInstanceValid(shape)
			&& shape.Shape != null && shape.IsInsideTree()).ToArray();
		if (shapes.Length == 0) return false;
		Transform3D oldPose = CharBody3D.GlobalTransform;
		Basis upright = (new Basis(new Quaternion(Up, Vertical)) * oldPose.Basis).Orthonormalized();
		Vector3 right = seat.GDNode3D.GlobalBasis.X.Slide(Vertical).Normalized();
		Vector3 forward = -seat.GDNode3D.GlobalBasis.Z.Slide(Vertical).Normalized();
		if (!right.IsFinite() || !forward.IsFinite() || right.LengthSquared() < .001f || forward.LengthSquared() < .001f)
			return false;
		// NPC NodeSize is its scale, not the character collision-box dimensions.
		// In particular the default model is 5.8 studs tall at unit NodeSize.
		// Derive the feet and horizontal extents from every actual collider.
		float foot = float.PositiveInfinity, rightExtent = 0, forwardExtent = 0;
		foreach (CollisionShape3D shape in shapes)
		{
			Aabb bounds = shape.Shape!.GetDebugMesh().GetAabb();
			Transform3D relative = new Transform3D(upright, Vector3.Zero) * oldPose.AffineInverse() * shape.GlobalTransform;
			for (int corner = 0; corner < 8; corner++)
			{
				Vector3 point = relative * bounds.GetEndpoint(corner);
				foot = Mathf.Min(foot, point.Dot(Vertical));
				rightExtent = Mathf.Max(rightExtent, Mathf.Abs(point.Dot(right)));
				forwardExtent = Mathf.Max(forwardExtent, Mathf.Abs(point.Dot(forward)));
			}
		}
		if (!float.IsFinite(foot) || !float.IsFinite(rightExtent) || !float.IsFinite(forwardExtent)) return false;
		Vector3 origin = seat.Position + Vertical * (seat.NodeSize.Y * .5f + .5f);
		List<Vector3> candidates = [];
		foreach (float scale in new[] { 1f, 1.5f, 2f, 3f, 4f })
		{
			float side = (seat.NodeSize.X * .5f + rightExtent + .25f) * scale;
			float end = (seat.NodeSize.Z * .5f + forwardExtent + .25f) * scale;
			candidates.Add(origin + right * side); candidates.Add(origin - right * side);
			candidates.Add(origin + forward * end); candidates.Add(origin - forward * end);
		}
		var space = CharBody3D.GetWorld3D().DirectSpaceState;
		var groundExclusions = new Godot.Collections.Array<Rid> { CharBody3D.GetRid() };
		if (seat.RobloxSourceClass == "VehicleSeat")
		{
			foreach (var body in _seatCollisionBodies)
				if (GodotObject.IsInstanceValid(body)) groundExclusions.Add(body.GetRid());
			// Hinged wheels can live outside the seat's rigid weld assembly.
			// They must still block a standing pose, but cannot support one.
			seat.AddVehicleGroundExclusions(groundExclusions);
		}
		foreach (Vector3 candidate in candidates)
		{
			// Place feet on nearby walkable ground, then validate the entire body.
			// A blocked exit must keep its occupant, rather than clip or drop them.
			using var groundQuery = PhysicsRayQueryParameters3D.Create(candidate, candidate - Vertical * 8,
				CharBody3D.CollisionMask, groundExclusions);
			using var ground = space.IntersectRay(groundQuery);
			if (ground.Count == 0 || ((Vector3)ground["normal"]).Dot(Vertical) < .7f) continue;
			Vector3 grounded = (Vector3)ground["position"] + Vertical * (.03f - foot);
			Transform3D next = new(upright, grounded);
			bool clear = true;
			foreach (CollisionShape3D shape in shapes)
			{
				using var query = new PhysicsShapeQueryParameters3D
				{
					Shape = shape.Shape, Transform = next * oldPose.AffineInverse() * shape.GlobalTransform,
					CollisionMask = CharBody3D.CollisionMask, CollideWithBodies = true, CollideWithAreas = false,
					Exclude = new Godot.Collections.Array<Rid> { CharBody3D.GetRid() }
				};
				if (space.IntersectShape(query, 1).Count == 0) continue;
				clear = false; break;
			}
			if (!clear) continue;
			Vector3 inherited = VehicleWeldAssembly.TryGetLinearVelocity(seat, out Vector3 assemblyVelocity)
				? assemblyVelocity : seat.Velocity;
			// Move clear while the car's collision exceptions still cover the
			// character. Unsitting first can restore an overlapping collider.
			CharBody3D.GlobalTransform = next;
			CharBody3D.ForceUpdateTransform();
			Unsit(false);
			if (this is Player player) player.RequestedPushVelocity = Vector3.Zero;
			CharacterVelocity = LimitOwnVelocity(inherited);
			if (jump) CharacterVelocity = SetAxisOf(CharacterVelocity, Vertical, JumpPower);
			Velocity = CharacterVelocity;
			if (jump)
			{
				if (JumpSound != null && !JumpSound.Playing) JumpSound.Play();
				Jumped.Invoke();
			}
			return true;
		}
		return false; // Keep the occupant attached when every exit is obstructed.
	}

	private Seat? _lastExitedSeat;
	private ulong _seatTouchBlockedUntil;
	internal bool CanTouchSit(Seat seat) => !IsDead && !IsDeleted
		&& (!ReferenceEquals(_lastExitedSeat, seat) || Time.GetTicksMsec() >= _seatTouchBlockedUntil);
	internal bool IsRecentVehicleExitBody(Physical body) => _lastExitedSeat is { IsDeleted: false, RobloxSourceClass: "VehicleSeat" } seat
		&& Time.GetTicksMsec() < _seatTouchBlockedUntil
		&& ReferenceEquals(VehicleWeldAssembly.ResolveOwner(seat), body);

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable, CallLocal = true)]
	private async void NetSit(string seatID)
	{
		int requestingPeerID = RemoteSenderId;
		// Server-authorized RPCs can still be requested by clients. A client may
		// only sit its own Player character, and only while physically near the
		// requested seat; server scripts retain their local NPC/teleport path.
		if (requestingPeerID > 1 && (this is not Player requestingPlayer
			|| requestingPlayer.PeerID != requestingPeerID
			|| !Root.Network.IsCurrentPlayerSession(requestingPlayer))) return;
		int generation = ++_sitRequestGeneration;
		NetworkedObject? netObj = await Root.WaitForNetObjectAsync(seatID);

		if (IsDeleted || IsDead || generation != _sitRequestGeneration || netObj is not Seat seat || seat.IsDeleted) return;
		if (requestingPeerID > 1 && (this is not Player seatedRequester
			|| seatedRequester.PeerID != requestingPeerID
			|| !Root.Network.IsCurrentPlayerSession(seatedRequester)
			|| seatedRequester.GetGlobalPosition().DistanceTo(seat.GetGlobalPosition()) > 8f)) return;
		// Sit() is also reachable through a client RPC, so the touch callback's
		// eligibility checks are not an authority boundary. Recheck after the await
		// and before claiming the seat to reject stale or disallowed requests.
		if (seat.RobloxDisabled || (this is Player ? !seat.CanPlayerSit : !seat.CanNPCSit)) return;
		if (seat.Occupant is NPC occupant && !ReferenceEquals(occupant, this)) return;
		InternalSit(seat);
	}

	private void InternalSit(Seat seat)
	{
		if (IsSitting && ReferenceEquals(_sittingIn, seat) && OverrideNetworkTransform) return;
		// Keep the seat's single-occupant invariant even when two touch/RPC sit
		// requests complete in the same frame after waiting for network objects.
		if (seat.Occupant is NPC occupant && !ReferenceEquals(occupant, this))
			occupant.Unsit(false);
		if (IsSitting && SittingIn != null && !ReferenceEquals(SittingIn, seat))
		{
			ReleaseSeatWeld();
			SittingIn.Occupant = null;
			SittingIn.InvokeVacated(this);
		}
		IsSitting = true;
		CharacterVelocity = Vector3.Zero;
		Velocity = Vector3.Zero;
		// The browser pose reads the physics body directly, including while
		// seated. Clear its previous airborne velocity when attaching to a seat.
		if (CharBody3D != null && GodotObject.IsInstanceValid(CharBody3D)) CharBody3D.Velocity = Vector3.Zero;
		if (this is Player sittingPlayer)
		{
			sittingPlayer.IsMoving = false;
			sittingPlayer.RequestedPushVelocity = Vector3.Zero;
		}
		ApplySeatCollisionExceptions(seat);
		RefreshSeatCollision();
		OverrideNetworkTransform = true;
		SetPhysicsProcess(true);
		SittingIn = seat;
		seat.Occupant = this;
		CreateSeatWeld(seat);
		seat.InvokeSat(this);
		ApplySitPose();
		Seated.Invoke(seat);
	}

	private void ApplySitPose()
	{
		CharacterModel? character = Character;
		if (character == null || ReferenceEquals(_sitPoseModel, character)) return;
		if (_sitPoseModel is { IsDeleted: false } oldSitPose)
			oldSitPose.SetBlendValue(CharacterModel.CharacterModelBlendEnum.Sitting, 0);
		_sitPoseModel = character;
		character.SetBlendValue(CharacterModel.CharacterModelBlendEnum.Sitting, 1);
	}

	private void ClearSitPose()
	{
		if (_sitPoseModel is { IsDeleted: false } sittingCharacter)
			sittingCharacter.SetBlendValue(CharacterModel.CharacterModelBlendEnum.Sitting, 0);
		else if (Character is { IsDeleted: false } character)
			character.SetBlendValue(CharacterModel.CharacterModelBlendEnum.Sitting, 0);
		_sitPoseModel = null;
	}

	private void CreateSeatWeld(Seat seat)
	{
		if (!Root.Network.IsServer || _seatWeld != null || Character == null) return;
		Instance? torso = null;
		foreach (Instance child in Character.GetChildren()) if (child.Name == "Torso") { torso = child; break; }
		if (torso == null) return;
		Weld weld = New<Weld>();
		weld.Name = "SeatWeld";
		weld.RobloxSourceClass = "Weld";
		weld.IsControllerSeatWeld = true;
		weld.Part0 = seat;
		weld.Part1 = torso;
		weld.C0 = new Transform3D(Basis.Identity, SeatOffset);
		_seatWeld = weld;
		weld.Deleted += () => { if (ReferenceEquals(_seatWeld, weld)) { _seatWeld = null; Unsit(false); } };
		weld.Parent = seat;
	}

	private void ReleaseSeatWeld()
	{
		Weld? weld = _seatWeld;
		_seatWeld = null;
		if (weld != null && !weld.IsDeleted) weld.Destroy();
	}

	private void RefreshSeatCollision()
	{
		// Sitting may begin inside a physics contact callback. Defer shape
		// changes until queries finish; the assembly exceptions apply immediately.
		Callable.From(() =>
		{
			if (!IsDeleted) SetCollisionDisabled(IsSitting || this is Player player && !player.IsReadyForContact);
		}).CallDeferred();
	}

	internal void ReleaseDeletedSeat(Seat seat)
	{
		if (Root?.Network?.IsServer != true || !IsSitting || !ReferenceEquals(_sittingIn, seat)) return;
		_sitRequestGeneration++;
		IsSitting = false;
		ReleaseSeatWeld();
		ClearSeatCollisionExceptions();
		RefreshSeatCollision();
		OverrideNetworkTransform = false;
		SittingIn = null;
		seat.Occupant = null;
		seat.InvokeVacated(this);
		ClearSitPose();
		Unseated.Invoke(seat);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable, CallLocal = true)]
	private void NetJumpFromSeat()
	{
		_sitRequestGeneration++;
		if (IsSitting)
		{
			// Unsit the NPC
			IsSitting = false;
			ReleaseSeatWeld();
			ClearSeatCollisionExceptions();
			RefreshSeatCollision();
			OverrideNetworkTransform = false;
			if (SittingIn != null)
			{
				Seat seat = SittingIn;
				_lastExitedSeat = seat;
				_seatTouchBlockedUntil = Time.GetTicksMsec() + 750;
				seat.Occupant = null;
				seat.InvokeVacated(this);
				SittingIn = null;
				Unseated.Invoke(seat);
			}

			ClearSitPose();
		}
	}

	[ScriptMethod]
	public void EquipTool(Tool tool)
	{
		if (_characterRemovalDepth != 0 || IsDead || tool == null || tool.IsDeleted || !tool.CanRobloxEquip()
			|| Root.IsLegacyWorld && this is Player && Character is not { IsDeleted: false }) return;
		Rpc(nameof(NetEquipTool), tool.NetworkedObjectID);
	}

	private sealed class BrowserInventoryEquip(Tool tool, CharacterModel? character)
	{
		internal readonly Tool Tool = tool;
		internal readonly CharacterModel? Character = character;
		internal readonly Tool.BrowserEquipInput Input = new();
		internal int? Generation;
	}

	internal void RequestBrowserInventoryEquip(Tool tool)
	{
		if (HasPendingBrowserInventoryEquip(tool)) return;
		var request = new BrowserInventoryEquip(tool, Character);
		_browserInventoryEquip = request;
		try { EquipTool(tool); }
		finally
		{
			if (!request.Generation.HasValue && ReferenceEquals(_browserInventoryEquip, request))
				_browserInventoryEquip = null;
		}
	}

	internal bool HasPendingBrowserInventoryEquip(Tool tool) =>
		_browserInventoryEquip is { } request && ReferenceEquals(request.Tool, tool)
		&& ReferenceEquals(request.Character, Character) && request.Generation == _toolActionGeneration;

	internal void BufferBrowserInventoryEquipInput(Tool tool, bool active, (Vector3 From, Vector3 Ray)? aim = null)
	{
		if (HasPendingBrowserInventoryEquip(tool)) _browserInventoryEquip!.Input.RecordEdge(active, aim);
	}

	internal bool TryBufferBrowserInventoryEquipRemote(Tool tool, NetworkEvent remote, object?[] args, int bytes)
	{
		if (!HasPendingBrowserInventoryEquip(tool)) return false;
		_browserInventoryEquip!.Input.RecordRemote(remote, args, bytes);
		return true;
	}

	internal void CancelBrowserInventoryEquip(Tool tool)
	{
		if (!HasPendingBrowserInventoryEquip(tool)) return;
		_browserInventoryEquip = null;
		_toolActionGeneration++;
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable, CallLocal = true)]
	private async void NetEquipTool(string networkID)
	{
		// NetworkedObject.RemoteSenderId is cleared when the synchronous RPC
		// dispatch returns, so capture authority before any object wait yields.
		int requestingPeerID = RemoteSenderId;
		await CompleteToolEquipAsync(networkID, requestingPeerID);
	}

	internal Task CompleteToolEquipAsync(string networkID) => CompleteToolEquipAsync(networkID, RemoteSenderId);

	private async Task CompleteToolEquipAsync(string networkID, int requestingPeerID)
	{
		if (_characterRemovalDepth != 0 || !IsRemoteToolEquipIDKnown(networkID, requestingPeerID)) return;
		bool requiresCharacter = Root.IsLegacyWorld && this is Player;
		CharacterModel? equipCharacter = Character;
		bool CharacterIsCurrent() => !requiresCharacter || equipCharacter is { IsDeleted: false }
			&& ReferenceEquals(Character, equipCharacter);
		if (!CharacterIsCurrent()) return;
		int generation = ++_toolActionGeneration;
		BrowserInventoryEquip? request = _browserInventoryEquip;
		if (request is { Generation: null } && request.Tool.NetworkedObjectID == networkID
			&& ReferenceEquals(request.Character, equipCharacter))
			request.Generation = generation;
		else
			request = _browserInventoryEquip = null;
		NetworkedObject? netObj;
		try { netObj = await Root.WaitForNetObjectAsync(networkID); }
		finally
		{
			if (ReferenceEquals(_browserInventoryEquip, request)) _browserInventoryEquip = null;
		}

		if (IsDeleted || _characterRemovalDepth != 0 || generation != _toolActionGeneration
			|| netObj is not Tool tool || tool.IsDeleted) return;
		if (!CharacterIsCurrent()) return;
		if (!IsRemoteToolEquipAuthorized(tool, requestingPeerID)) return;
		if (request != null && (this is not Player browserPlayer || !ReferenceEquals(tool, request.Tool)
			|| !Root.Network.IsCurrentPlayerSession(browserPlayer) || !Root.Network.CanReceiveBrowserToolInput(browserPlayer)
			|| tool.Holder != null && tool.Holder != this
			|| !ReferenceEquals(tool.Parent, browserPlayer.Inventory)
				&& (equipCharacter == null || !ReferenceEquals(tool.Parent, equipCharacter)))) return;
		// The character or tool can change while the network object is loading.
		if (HasAuthority && (IsDead || !tool.CanRobloxEquip())) return;
		// Replacing a held tool must be one authoritative transition. Separate
		// unequip/equip RPCs race the generation guard and can strand the old
		// tool under the character while Holder still points at this NPC.
		if (HasAuthority && HoldingTool is Tool previous && previous != tool)
		{
			HoldingTool = null;
			bool returnToInventory = this is Player;
			bool dropPrevious = !returnToInventory && previous.Droppable;
			previous.Holder = null;
			if (IsDeleted || generation != _toolActionGeneration || !CharacterIsCurrent() || HoldingTool != null || previous.Holder != null) return;
			InternalDetachTool();
			Instance destination = returnToInventory ? ((Player)this).Inventory
				: dropPrevious ? Root.Environment : this;
			previous.Parent = destination;
			// Parent/ancestry listeners can synchronously request a newer tool
			// action. The old transition must not clear or detach that new owner.
			if (IsDeleted || generation != _toolActionGeneration || !CharacterIsCurrent() || HoldingTool != null
				|| previous.Holder != null || !ReferenceEquals(previous.Parent, destination)) return;
			bool previousTransitionCompleted = dropPrevious
				? previous.InvokeDropped()
				: previous.InvokeUnequipped();
			// Tool callbacks are synchronous and may request a newer equip or
			// replace the character. Do not overwrite that newer holder here.
			if (!previousTransitionCompleted || IsDeleted || generation != _toolActionGeneration || !CharacterIsCurrent()) return;
		}

		if (!CharacterIsCurrent()) return;
		HoldingTool = tool;
		// If is authority, attach the tool
		if (HasAuthority)
		{
			tool.Holder = this;
			if (!CharacterIsCurrent())
			{
				// A Holder callback can delete the model without assigning a new
				// Character (and therefore without advancing the action generation).
				// Release only this still-owned incoming selection; its backpack
				// parent has not been changed yet.
				if (!IsDeleted && generation == _toolActionGeneration && HoldingTool == tool && tool.Holder == this)
				{
					HoldingTool = null;
					tool.Holder = null;
				}
				return;
			}
			if (IsDeleted || generation != _toolActionGeneration || HoldingTool != tool || tool.Holder != this) return;
			CharacterModel? destinationCharacter = requiresCharacter ? equipCharacter : Character;
			bool parentToCharacter = Root.IsLegacyWorld && destinationCharacter != null;
			tool.Parent = parentToCharacter ? destinationCharacter : this;
			if (IsDeleted || generation != _toolActionGeneration || HoldingTool != tool || tool.Holder != this
				|| !CharacterIsCurrent() || !ReferenceEquals(tool.Parent, parentToCharacter ? destinationCharacter : this)) return;
			// Character-parented legacy tools bypass this NPC's ChildAdded hook.
			if (parentToCharacter) InternalAttachTool(tool);
			if (IsDeleted || generation != _toolActionGeneration || !CharacterIsCurrent() || HoldingTool != tool || tool.Holder != this) return;
		}

		// The same ordered buffer spans both the inventory wait and the
		// Equipped/Selected callbacks, including the original mouse ray.
		tool.InvokeEquipped(request?.Input);
	}

	private bool IsRemoteToolEquipAuthorized(Tool tool, int requestingPeerID)
	{
		Player? player = this as Player;
		bool senderOwnsPlayer = player != null && player.PeerID == requestingPeerID
			&& Root.Network.IsCurrentPlayerSession(player);
		bool alreadyHeldByPlayer = tool.Holder == this && HoldingTool == tool;
		bool availableInInventory = player != null && tool.Holder == null
			&& ReferenceEquals(tool.Parent, player.Inventory);
		return IsToolEquipRequestAllowed(Root.Network.IsServer, requestingPeerID,
			player?.PeerID ?? 0, senderOwnsPlayer, alreadyHeldByPlayer, availableInInventory);
	}

	private bool IsRemoteToolEquipIDKnown(string networkID, int requestingPeerID)
	{
		if (!Root.Network.IsServer || requestingPeerID <= 1) return true;
		if (this is not Player player || player.PeerID != requestingPeerID
			|| !Root.Network.IsCurrentPlayerSession(player)) return false;
		if (player.HoldingTool is Tool held && held.NetworkedObjectID == networkID && held.Holder == player) return true;
		return player.Inventory.GetChildren().OfType<Tool>()
			.Any(tool => tool.NetworkedObjectID == networkID && tool.Holder == null);
	}

	internal static bool IsToolEquipRequestAllowed(bool isServer, int senderPeerID, int playerPeerID,
		bool senderOwnsPlayer, bool alreadyHeldByPlayer, bool availableInInventory) =>
		!isServer || senderPeerID <= 1 || senderPeerID == playerPeerID && senderOwnsPlayer
			&& (alreadyHeldByPlayer || availableInInventory);

	/// <summary>
	/// Attach tool to hand
	/// </summary>
	/// <param name="tool"></param>
	private async void InternalAttachTool(Tool tool)
	{
		int generation = _toolActionGeneration;
		CharacterModel? character = Character;
		tool.Holder = this;
		// Holder.PropertyChanged runs synchronously. A listener can unequip or
		// replace the tool before the remote transform is created below.
		if (IsDeleted || generation != _toolActionGeneration || tool.IsDeleted || HoldingTool != tool
			|| tool.Holder != this || !ReferenceEquals(Character, character)
			|| !ReferenceEquals(tool.Parent, this) && !ReferenceEquals(tool.Parent, character)) return;

		if (_toolRemoteTransform != null && Node.IsInstanceValid(_toolRemoteTransform))
		{
			_toolRemoteTransform.QueueFree();
		}

		_toolRemoteTransform = new()
		{
			UpdatePosition = true,
			UpdateRotation = true,
			UpdateScale = false
		};

		if (character != null && !character.IsDeleted)
		{
			Dynamic attachment = character.GetAttachment(CharacterModel.CharacterAttachmentEnum.HandRight);
			attachment.GDNode.AddChild(_toolRemoteTransform, @internal: Node.InternalMode.Back);
		}

		// stick and stones
		// this is needed because GetPath doesn't update when it entered tree
		await Globals.Singleton.WaitFrame();
		if (IsDeleted || generation != _toolActionGeneration || HoldingTool != tool || tool.IsDeleted || tool.Holder != this
			|| !ReferenceEquals(Character, character) || !ReferenceEquals(tool.Parent, this) && !ReferenceEquals(tool.Parent, character)
			|| _toolRemoteTransform == null || !GodotObject.IsInstanceValid(_toolRemoteTransform)
			|| !GodotObject.IsInstanceValid(tool.GDNode) || !_toolRemoteTransform.IsInsideTree() || !tool.GDNode.IsInsideTree())
			return;
		_toolRemoteTransform.Position = new Vector3(0, 0, 0);
		_toolRemoteTransform.RotationDegrees = new Vector3(0, -90, -90);
		_toolRemoteTransform.UpdateScale = false;
		_toolRemoteTransform.RemotePath = _toolRemoteTransform.GetPathTo(tool.GDNode);
	}

	protected void InvalidateToolActionsForCharacterReset()
	{
		_toolActionGeneration++;
		// An attachment continuation from before the reset is now stale. Rebuild
		// the current held tool's hand link under the new generation.
		if (HoldingTool is Tool held && !held.IsDeleted && HasAuthority)
			InternalAttachTool(held);
	}

	internal void InternalDetachTool()
	{
		if (_toolRemoteTransform != null && Node.IsInstanceValid(_toolRemoteTransform))
		{
			_toolRemoteTransform?.QueueFree();
		}

		Character?.SetBlendValue(CharacterModel.CharacterModelBlendEnum.ToolHoldRight, 0);
	}

	[ScriptMethod, ScriptLegacyMethod("DropTools")]
	public void DropTool()
	{
		if (_characterRemovalDepth == 0 && HoldingTool is Tool tool) Rpc(nameof(NetDropTool), tool.NetworkedObjectID);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable, CallLocal = true)]
	private async void NetDropTool(string id)
	{
		int requestingPeerID = RemoteSenderId;
		if (Root.Network.IsServer && requestingPeerID > 1
			&& (this is not Player player || player.PeerID != requestingPeerID
				|| !Root.Network.IsCurrentPlayerSession(player))) return;
		await CompleteToolDropAsync(id);
	}

	internal async Task CompleteToolDropAsync(string id)
	{
		if (_characterRemovalDepth != 0 || HoldingTool is not Tool requestedTool || requestedTool.NetworkedObjectID != id) return;
		int generation = ++_toolActionGeneration;
		NetworkedObject? netObj = await Root.WaitForNetObjectAsync(id);

		if (!IsDeleted && _characterRemovalDepth == 0 && generation == _toolActionGeneration && netObj is Tool tool && !tool.IsDeleted
			&& tool.Droppable && HoldingTool == tool)
		{
			HoldingTool = null;
			tool.Holder = null;
			if (IsDeleted || generation != _toolActionGeneration || HoldingTool != null || tool.Holder != null) return;
			InternalDetachTool();
			tool.Reparent(Root.Environment);
			if (IsDeleted || generation != _toolActionGeneration || HoldingTool != null
				|| tool.Holder != null || !ReferenceEquals(tool.Parent, Root.Environment)) return;
			tool.InvokeDropped();
		}
	}

	[ScriptMethod]
	public void LoadAppearance(int userID)
	{
		if (Character is PolytorianModel ptm)
		{
			ptm.LoadAppearance(userID, Root.PlayerDefaults.LoadAppearanceTools);
		}
	}

	[ScriptMethod]
	public void ClearAppearance()
	{
		if (Character is PolytorianModel ptm)
		{
			ptm.ClearAppearance();
		}
	}

	[ScriptMethod]
	public void SetNavDestination(Vector3 pos)
	{
		MoveTarget = null;
		if (_navAgent == null)
		{
			_navAgentContainer = new()
			{
				TopLevel = true,
			};
			Quaternion q = Quaternion;
			Quaternion = Quaternion.Identity;
			_navAgent = new()
			{
				// Roblox MoveTo reports success only near its requested goal. The
				// native 2.25-unit waypoint tolerance can finish the path before
				// the 0.5-unit arrival check has any chance to succeed.
				PathDesiredDistance = Root.IsRobloxCompatibilityWorld ? 0.25f : NavigationDistance,
				TargetDesiredDistance = 0.5f,
				PathMaxDistance = 3f,
			};
			Quaternion = q;

			_navAgentContainer.AddChild(_navAgent);
			GDNode3D.AddChild(_navAgentContainer);
			if (Globals.IsInGDEditor)
			{
				_navAgent.DebugEnabled = true;
			}

			_navAgent.NavigationFinished += OnNavFinished;
			NavDestinationReached = false;
		}
		_navAgent.TargetPosition = pos;
	}

	internal bool TryGetBrowserNavigationDirection(out Vector3 direction)
	{
		direction = Vector3.Zero;
		NavigationAgent3D? agent = _navAgent;
		if (agent == null || _navAgentContainer == null || CharBody3D == null || RobloxPlatformStand || IsSitting || IsDead)
			return false;
		_navAgentContainer.Position = CharBody3D.IsOnFloor()
			? NavigationServer3D.MapGetClosestPoint(Root.World3D.NavigationMap, GetGlobalPosition())
			: GetGlobalPosition();
		Vector3 next = agent.GetNextPathPosition();
		// GetNextPathPosition can synchronously finish and clear the request.
		if (!ReferenceEquals(_navAgent, agent)) return false;
		direction = (next - GetGlobalPosition()).Slide(Vertical);
		if (!direction.IsFinite() || direction.LengthSquared() < 0.0001f) direction = Vector3.Zero;
		else direction = direction.Normalized();
		return true;
	}

	private void OnNavFinished()
	{
		_navAgentContainer?.QueueFree();
		_navAgentContainer = null;
		_navAgent = null;
		NavDestinationReached = true;
		NavFinished.Invoke();
	}

	internal void CancelHumanoidNavigation()
	{
		if (_navAgent != null) _navAgent.NavigationFinished -= OnNavFinished;
		_navAgentContainer?.QueueFree();
		_navAgentContainer = null;
		_navAgent = null;
		NavDestinationReached = false;
		CharacterVelocity = CharacterVelocity.Project(Vertical);
	}

	[ScriptMethod]
	public void Respawn()
	{
		InvalidateToolActionsForCharacterReset();
		// Resetting while seated must not preserve a seat lock at the spawn point.
		if (IsSitting) Unsit(false);
		Health = MaxHealth;
		Anchored = false;
		IsDead = false;

		if (Character is PolytorianModel ptmodel)
		{
			ptmodel.StopRagdoll();
		}
		CharacterVelocity = Vector3.Zero;

		OverrideCanCollide = false;
		UpdateCollision();
	}

	[ScriptMethod]
	public void TakeDamage(float dmg)
	{
		if (!float.IsFinite(dmg) || dmg <= 0 || RobloxForceField.Protects(Character)) return;
		Health -= dmg;
	}

	[ScriptMethod]
	public void Heal(float amount)
	{
		Health += amount;
	}
}
