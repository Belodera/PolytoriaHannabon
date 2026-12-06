using Godot;
using System;
using System.Collections.Generic;
using Polytoria.Datamodel;
using Polytoria.Datamodel.Services;
using Polytoria.Utils;

namespace Polytoria.Providers.PlayerMovement;

public class DefaultMovement : IPlayerMovement
{
	// Speeds are in native studs/second. These ratios preserve responsive
	// controls while letting velocity, rather than key state, drive locomotion.
	private const float GroundAccelerationScale = 5.0f;
	private const float GroundBrakingScale = 7.5f;
	private const float AirAccelerationScale = 1.75f;
	private const float AirBrakingScale = 0.625f;
	private const float AnimationMoveThreshold = 0.2f;

	public Player Target { get; set; } = null!;

	public World Root { get; set; } = null!;

	public InputSnapshot SampleInput(double delta)
	{
		Camera? cam = Root.Environment.CurrentCamera;
		Vector3 moveDirection = Vector3.Zero;
		Quaternion camRotation = Quaternion.Identity;
		float forwardInput = 0f;
		bool jump = false;
		bool sprint = false;
		bool camLocked = false;

		if (cam != null && Root.Input.IsGameFocused && Target.CanMove && !Target.IsDead && !Target.RobloxPlatformStand)
		{
			Basis facingRot = cam.Camera3D.GlobalBasis;
			camRotation = facingRot.Orthonormalized().GetRotationQuaternion();

			float forwardStrength = Input.GetActionStrength("forward");
			float backwardStrength = Input.GetActionStrength("backward");
			forwardInput = forwardStrength - backwardStrength;

			Vector3 vertical = Target.Vertical;

			Quaternion verticalize = new(facingRot.Y, vertical);
			moveDirection = (verticalize * (
				(facingRot.Z * -forwardInput) +
				(facingRot.X * (Input.GetActionStrength("rightward") - Input.GetActionStrength("leftward")))
			)).Slide(vertical).LimitLength(1);

			bool initialSprintOverride = Target.SprintOverride;
			jump = Input.IsActionPressed("jump");
			if (!jump && OS.HasFeature("mobile") && !Target.IsSitting && !Target.IsClimbing
				&& Target.Character?.FindChild<RobloxHumanoid>("Humanoid") is { AutoJumpEnabled: true })
				jump = Target.HasAutoJumpObstacle(moveDirection, -Root.Environment.Gravity.Dot(vertical));
			sprint = Input.IsActionPressed("sprint") || initialSprintOverride;

			if (Target.SprintHoldAgain)
			{
				sprint = Target.SprintOverride = false;
				if (Input.IsActionJustReleased("sprint") || initialSprintOverride)
				{
					Target.SprintHoldAgain = false;
				}
			}

			switch (Target.RotationMode)
			{
				case Player.PlayerRotationModeEnum.Automatic:
					camLocked = cam.IsFirstPerson || cam.CtrlLocked;
					break;
				case Player.PlayerRotationModeEnum.CameraLocked:
					camLocked = true;
					break;
				case Player.PlayerRotationModeEnum.Movement:
					camLocked = false;
					break;
				case Player.PlayerRotationModeEnum.MovementCtrlLockOnly:
					camLocked = cam.IsFirstPerson;
					break;
			}
		}

		return new()
		{
			Delta = delta,
			MoveDirection = moveDirection,
			Jump = jump,
			Sprint = sprint,
			ForwardInput = forwardInput,
			CameraRotation = camRotation,
			CamLocked = camLocked
		};
	}

	public void ProcessInput(InputSnapshot snapshot)
		=> ProcessInputCore(snapshot, null);

	internal void ProcessTimedInput(InputSnapshot snapshot, double movementSeconds)
		=> ProcessInputCore(snapshot, movementSeconds, verticalTimeScale: snapshot.Delta / movementSeconds);

	internal static bool SameMovementLifetime(Player player,long spawn,CharacterModel? character)
		=>!player.IsDeleted&&player.RobloxSpawnSequence==spawn&&ReferenceEquals(player.Character,character)
			&&(character==null||!character.IsDeleted);

	internal bool ProcessTimedInputs(InputSnapshot snapshot, IReadOnlyList<HannabonInputTimeline.Movement> commands,
		Action<long>? completedFence = null)
	{
		long spawn=Target.RobloxSpawnSequence;var character=Target.Character;
		if (commands.Count == 0) return SameMovementLifetime(Target, spawn, character);
		double movementSeconds = 0;
		for (int i = 0; i < commands.Count; i++) movementSeconds += commands[i].Seconds;
		double verticalTimeScale = movementSeconds > 0 ? snapshot.Delta / movementSeconds : 1.0;
		bool frameClocks = true;
		bool groundClock = true;
		for(int i=0;i<commands.Count;i++)
		{
			if(!SameMovementLifetime(Target,spawn,character))return false;
			var command=commands[i];
			if (command.JumpGeneration > 0)
			{
				if (snapshot.ServerAuthoritative && groundClock)
				{
					Target.TrackAuthoritativeGroundState(snapshot.Delta);
					groundClock = false;
					if (!SameMovementLifetime(Target,spawn,character)) return false;
				}
				if (Target.CanMove && !Target.IsDead && !Target.RobloxPlatformStand)
				{
					if (Target.IsSitting)
					{
						if (Target.SittingIn == null) Target.Jump();
					}
					else ApplyJumpInput(ref snapshot);
				}
				snapshot.Jump = false;
			}
			else
			{
				snapshot.MoveDirection=command.Move;snapshot.Sprint=command.Sprint;
				if (!frameClocks) snapshot.Jump=false;
				ProcessInputCore(snapshot, command.Seconds, frameClocks, verticalTimeScale, groundClock);
				frameClocks = false;
				groundClock = false;
			}
			if(!SameMovementLifetime(Target,spawn,character))return false;
			if(command.EndSequence>0)completedFence?.Invoke(command.EndSequence);
		}
		if (!SameMovementLifetime(Target,spawn,character)) return false;
		if (frameClocks)
		{
			// An idle jump marker consumes no motor time, but this physics frame
			// must still run its ordinary vertical motion and clocks exactly once.
			snapshot.MoveDirection = Vector3.Zero;
			snapshot.Sprint = false;
			snapshot.Jump = false;
			ProcessInputCore(snapshot, null, true, 1.0, groundClock);
		}
		return SameMovementLifetime(Target,spawn,character);
	}

	private void ApplyJumpInput(ref InputSnapshot snapshot)
	{
		if (snapshot.Swimming)
			snapshot.SwimVerticalInput = Mathf.Max(snapshot.SwimVerticalInput, 1.0f);
		else if (Target is Player browserPlayer && Root.Network.IsHannabonBrowserPeer(browserPlayer.PeerID))
			browserPlayer.JumpFromHannabonBrowserInput();
		else Target.Jump();
	}

	private void ProcessInputCore(InputSnapshot snapshot, double? ownerMovementSeconds, bool frameClocks = true,
		double verticalTimeScale = 1.0, bool groundClock = true)
	{
		long spawn=Target.RobloxSpawnSequence;var originalCharacter=Target.Character;
		bool Current()=>!ownerMovementSeconds.HasValue&&!snapshot.ServerAuthoritative
			||SameMovementLifetime(Target,spawn,originalCharacter);
		// Browser-authoritative players still pass through this provider while
		// seated. Do not let their movement snapshot replace the seat pose with a
		// walk/run state; the NPC seat path owns position and the sit blend.
		if (Target.IsSitting)
		{
			if (Target.SittingIn == null && snapshot.Jump)
			{
				Target.Jump();
				if(!Current())return;
				snapshot.Jump = false;
			}
		}
		if (Target.IsSitting)
		{
			Target.IsMoving = false;
			if (Target.SittingIn == null && snapshot.ServerAuthoritative&&frameClocks)
			{
				Vector3 up = Target.Vertical;
				Vector3 velocity = Target.CharacterVelocity.Project(up);
				if (!Target.CharBody3D.IsOnFloor()) velocity += up * (Root.Environment.Gravity.Dot(up) * (float)snapshot.Delta);
				else if (velocity.Dot(up) < 0) velocity = Vector3.Zero;
				Target.CharacterVelocity = Target.LimitOwnVelocity(velocity);
				Target.CharBody3D.Velocity = Target.CharacterVelocity;
				Target.CharBody3D.MoveAndSlide();
				if(!Current())return;
				Target.CharacterVelocity = Target.CharBody3D.Velocity;
				Target.ApplyInternalVelocity(Target.CharacterVelocity);
				if(!Current())return;
			}
			if (Target.Character is CharacterModel character)
			{
				character.SetState(CharacterModel.CharacterModelStateEnum.Idle);
				if(!Current())return;
				if (!Mathf.IsEqualApprox(character.CurrentSpeed, 1f)) character.SetAnimSpeed(1f);
			}
			return;
		}

		if (snapshot.ServerAuthoritative&&frameClocks&&groundClock)
			Target.TrackAuthoritativeGroundState(snapshot.Delta);
		if(!Current())return;
		bool isOnFloor = Target.CharBody3D.IsOnFloor();
		CharacterModel.CharacterModelStateEnum finalState = CharacterModel.CharacterModelStateEnum.Idle;

		double delta = snapshot.Delta;

		Vector3 vertical = Target.Vertical;

		Vector3 externalVelocity = Target.ExternalVelocity;
		bool hasExternalVelocity = externalVelocity.Slide(vertical).LengthSquared() > 0.0001f;
		bool immediateOwner = snapshot.ServerAuthoritative && Root.Network.IsHannabonBrowserPeer(Target.PeerID);
		Vector3? timedSwimHorizontalTarget=null;
		float timedSwimAcceleration=0;

		if (Target.CanMove && !Target.IsDead && !Target.RobloxPlatformStand)
		{
			float gdWalkSpeed = Target.WalkSpeed;
			// A zero SprintSpeed disables the native sprint mechanic. Roblox
			// compatibility defaults use this so Shift cannot override WalkSpeed.
			bool sprinting = snapshot.Sprint && Target.SprintSpeed > 0;

			Vector3 moveDirection = snapshot.MoveDirection;
			float forwardInput = snapshot.ForwardInput;

			// Handle jump
			if (snapshot.Jump)
			{
				ApplyJumpInput(ref snapshot);
				if(!Current())return;
			}

			// Sprint/Stamina
			if (sprinting && moveDirection != Vector3.Zero)
			{
				if (Target.Stamina > 0 || !Target.UseStamina)
				{
					gdWalkSpeed = Target.SprintSpeed;
				}
				else
				{
					sprinting = false;
					Target.SprintHoldAgain = true;
				}

					Target.RemoveStaminaTick(ownerMovementSeconds ?? delta);
			}
			else
			{
				Target.AddStaminaTick(ownerMovementSeconds ?? delta);
			}
			if(!Current())return;

			if (Target.IsClimbing)
			{
				float climbSpeed = Root.IsRobloxCompatibilityWorld
					? forwardInput * Target.WalkSpeed * 0.7f
					: forwardInput * gdWalkSpeed * Target.ClimbingTruss!.ClimbSpeed;

				// Lock to vertical only and add vertical velocity
				Target.CharacterVelocity = vertical * climbSpeed;

				finalState = CharacterModel.CharacterModelStateEnum.Climbing;
				Target.Character?.SetAnimSpeed(climbSpeed / 8);
				if(!Current())return;
			}
			else if (Target.JustFinishedClimbing)
			{
				Target.JustFinishedClimbing = false;
				Target.CharacterVelocity = Target.CharacterVelocity.Slide(vertical);
			}

			// Always rotate in first person
			if (snapshot.CamLocked)
			{
				Target.Quaternion = new Quaternion(vertical, Mathf.Pi) * (new Quaternion(snapshot.CameraRotation * Vector3.Up, vertical) * snapshot.CameraRotation);
				if(!Current())return;
			}

			Vector3 pushVelocity = hasExternalVelocity
				? externalVelocity.Slide(vertical)
				: Vector3.Zero;

			if (snapshot.Swimming && !Target.IsClimbing)
			{
				float swimSpeed = Root.IsRobloxCompatibilityWorld
					? Target.WalkSpeed * 0.875f : Mathf.Max(4.0f, gdWalkSpeed * 0.8f);
				float swimVertical = Mathf.Clamp(snapshot.SwimVerticalInput, -1.0f, 1.0f) * 10.0f;
				if (Mathf.Abs(swimVertical) < 0.01f)
					swimVertical = Mathf.Clamp((snapshot.WaterSurfaceY + 0.3f - Target.GetGlobalPosition().Y) * 2.8f, -10.0f, 10.0f);
				Vector3 swimTarget = moveDirection * swimSpeed + vertical * swimVertical + pushVelocity;
				float acceleration=Mathf.Max(swimSpeed,4.0f)*5.0f;
				if(ownerMovementSeconds.HasValue)
				{
					// Horizontal acceleration follows each accepted command's time
					// in the collision substeps below. Buoyancy owns one frame tick.
					timedSwimHorizontalTarget=swimTarget.Slide(vertical);
					timedSwimAcceleration=acceleration;
					Vector3 verticalVelocity=Target.CharacterVelocity.Project(vertical);
					if(frameClocks)verticalVelocity=verticalVelocity.MoveToward(swimTarget.Project(vertical),acceleration*(float)delta);
					Target.CharacterVelocity=Target.CharacterVelocity.Slide(vertical)+verticalVelocity;
				}
				else Target.CharacterVelocity = Target.CharacterVelocity.MoveToward(swimTarget, acceleration * (float)delta);
				Target.IsMoving = moveDirection.LengthSquared() > 0.01f || Mathf.Abs(snapshot.SwimVerticalInput) > 0.01f;
				Target.Character?.SetAnimSpeed(1.0f);
				if(!Current())return;
				finalState = CharacterModel.CharacterModelStateEnum.Idle;
			}
			if (moveDirection != Vector3.Zero && !Target.IsClimbing && !snapshot.Swimming)
			{
				Target.IsMoving = true;
				Vector3 targetHorizontalVelocity = moveDirection * gdWalkSpeed + pushVelocity;
				float accelerationScale = isOnFloor ? GroundAccelerationScale : AirAccelerationScale;
				if (gdWalkSpeed <= 0.0f)
					accelerationScale = isOnFloor ? GroundBrakingScale : AirBrakingScale;
				float acceleration = Mathf.Max(gdWalkSpeed, 1.0f) * accelerationScale;
				Target.CharacterVelocity = immediateOwner
					? HannabonCharacterPhysics.OwnerControlVelocity(Target.CharacterVelocity, targetHorizontalVelocity, vertical)
					: Target.CharacterVelocity.Slide(vertical)
					.MoveToward(targetHorizontalVelocity.Slide(vertical), acceleration * (float)delta)
					+ Target.CharacterVelocity.Project(vertical);

				if (!snapshot.CamLocked)
				{
					// Apply rotation by move direction
					Vector3 a = new Quaternion(Target.Up, vertical) * Target.Forward;
					Vector3 b = Target.CharacterVelocity.Slide(vertical).Normalized();
					float angle = Mathf.Asin(Mathf.Clamp(a.Cross(b).Dot(vertical), -1.0f, 1.0f));
					if (a.Dot(b) < 0) angle = Mathf.Pi - angle;
					if (angle > Mathf.Pi) angle -= Mathf.Tau;
					if(frameClocks)Target.Quaternion = new Quaternion(vertical, angle * MathUtils.ExpDecay((float)delta, NPC.BodyRotateLerp)) * Target.Quaternion;
					if(!Current())return;
				}


			}
			else if (!Target.IsClimbing && !snapshot.Swimming)
			{
				Target.IsMoving = false;

				if (hasExternalVelocity)
				{
					Target.CharacterVelocity = pushVelocity + Target.CharacterVelocity.Project(vertical);
				}
				else
				{
					// Brake quickly on ground and more gently in air. MoveToward
					// decelerates the vector, avoiding sideways velocity snapping.
					float braking = Mathf.Max(gdWalkSpeed, 1.0f) * (isOnFloor ? GroundBrakingScale : AirBrakingScale);
					Target.CharacterVelocity = immediateOwner
						? HannabonCharacterPhysics.OwnerControlVelocity(Target.CharacterVelocity, Vector3.Zero, vertical)
						: Target.CharacterVelocity.Slide(vertical)
						.MoveToward(Vector3.Zero, braking * (float)delta)
						+ Target.CharacterVelocity.Project(vertical);
				}
			}

			// Use the resulting horizontal velocity for both state and cycle speed.
			// This keeps the walk/run pose alive while braking and makes it stop at
			// the same time as the character instead of snapping to idle on key-up.
			if (!Target.IsClimbing && !snapshot.Swimming)
			{
				float horizontalSpeed = Target.CharacterVelocity.Slide(vertical).Length();
				bool hasMoveIntent = moveDirection.LengthSquared() > 0.01f;
				if (horizontalSpeed > AnimationMoveThreshold || hasMoveIntent)
				{
					bool running = sprinting && hasMoveIntent
						&& horizontalSpeed >= Mathf.Max(Target.WalkSpeed * 1.15f, Target.SprintSpeed * 0.82f);
					finalState = running ? CharacterModel.CharacterModelStateEnum.Running : CharacterModel.CharacterModelStateEnum.Walking;
					float animationSpeed = horizontalSpeed / (running ? 20.0f : 8.0f);
					if (hasMoveIntent) animationSpeed = Mathf.Max(animationSpeed, 0.25f);
					Target.Character?.SetAnimSpeed(animationSpeed);
					if(!Current())return;
				}
				else
				{
					Target.Character?.SetAnimSpeed(1.0f);
					if(!Current())return;
				}
			}

			if (!isOnFloor && !Target.IsClimbing && !snapshot.Swimming && Target.ShouldPlayAirborneAnimation)
			{
				Target.Character?.SetAnimSpeed(1);
				if(!Current())return;
				finalState = CharacterModel.CharacterModelStateEnum.Jumping;
			}

			// Remove debounce if touched the ground
			if (Target.ClimbDebounce && isOnFloor)
			{
				Target.ClimbDebounce = false;
			}

			if (Target.IsClimbing && isOnFloor)
			{
				Target.EndClimb();
			}
		}
		else
		{
			Target.CharacterVelocity = Target.CharacterVelocity.Project(vertical);
		}

		// The normal NPC physics loop applies gravity before this provider on a
		// local client. Browser players are server-authoritative and bypass that
		// loop, so apply it here only for their snapshots.
		if (snapshot.ServerAuthoritative&&frameClocks&&!ownerMovementSeconds.HasValue)
		{
			if (!snapshot.Swimming && !Target.IsClimbing && !isOnFloor)
				Target.CharacterVelocity += vertical * (Root.Environment.Gravity.Dot(vertical) * (float)delta);
			else if (!snapshot.Swimming && !Target.IsClimbing && isOnFloor && Target.CharacterVelocity.Dot(vertical) < 0)
				Target.CharacterVelocity = Target.CharacterVelocity.Slide(vertical);
			if (Target.CharBody3D.IsOnCeiling() && Target.CharacterVelocity.Dot(vertical) > 0)
				Target.CharacterVelocity = Target.CharacterVelocity.Slide(vertical);
		}
		Target.CharacterVelocity = Target.LimitOwnVelocity(Target.CharacterVelocity);

		Target.Character?.SetState(finalState);
		if(!Current())return;

		if (hasExternalVelocity&&frameClocks)
		{
			// Knockback must still decay when normal walking is disabled. Using a
			// zero WalkSpeed here made external velocity permanent and caused the
			// character to keep skating after input stopped.
			float decay = Mathf.Max(Target.WalkSpeed, 1f) * 60f * (float)delta;
			Target.ExternalVelocity = externalVelocity.Slide(vertical).MoveToward(Vector3.Zero, decay) + externalVelocity.Project(vertical);
		}

		Vector3 requestedVelocity = Target.CharacterVelocity;
		if (Target is Player pushPlayer) pushPlayer.RequestedPushVelocity = requestedVelocity;
		if (ownerMovementSeconds is double movementSeconds && delta > 0)
		{
		Vector3 horizontalVelocity = Target.CharacterVelocity.Slide(vertical);
		Vector3 verticalVelocity = Target.CharacterVelocity.Project(vertical);
		// Horizontal displacement uses accepted command time. Share this server
		// tick's vertical time across the same collision steps so gravity neither
		// accelerates during catch-up nor stops when a packet changes direction.
		int movementSteps = Math.Clamp((int)Math.Ceiling(movementSeconds / delta), 1, 32);
		for (int movementStep = 0; movementStep < movementSteps; movementStep++)
		{
			double seconds = Math.Min(delta, Math.Max(0, movementSeconds - movementStep * delta));
			float scale = (float)(seconds / delta);
			double verticalSeconds = seconds * verticalTimeScale;
			float verticalScale = (float)(verticalSeconds / delta);
			if(timedSwimHorizontalTarget.HasValue)
				horizontalVelocity=horizontalVelocity.MoveToward(timedSwimHorizontalTarget.Value,timedSwimAcceleration*(float)seconds);
			if (!snapshot.Swimming && !Target.IsClimbing)
			{
				if (!Target.CharBody3D.IsOnFloor())
					verticalVelocity += vertical * (Root.Environment.Gravity.Dot(vertical) * (float)verticalSeconds);
				else if (verticalVelocity.Dot(vertical) < 0)
					verticalVelocity = verticalVelocity.Slide(vertical);
			}
			Target.CharBody3D.Velocity = horizontalVelocity * scale + verticalVelocity * verticalScale;
			Vector3 movementStart = Target.CharBody3D.GlobalPosition;
			// A command can span multiple collision steps. Landing in the first
			// step must make the next step eligible for a stair sweep; the floor
			// state captured before the whole command is already obsolete then.
			bool groundedBeforeMove = Target.CharBody3D.IsOnFloor();
			Target.CharBody3D.MoveAndSlide();
			if(!Current())return;
			if (verticalScale > 0)
				verticalVelocity = Target.CharBody3D.Velocity.Project(vertical) / verticalScale;
			if (scale > 0) horizontalVelocity = Target.CharBody3D.Velocity.Slide(vertical) / scale;
			else horizontalVelocity = Vector3.Zero;
			if (groundedBeforeMove && Target.IsMoving && !Target.IsClimbing && !Target.IsSitting && !snapshot.Swimming && requestedVelocity.Dot(vertical) <= 0.01f
				&& Target.TryTimedStepUp(requestedVelocity, (float)seconds, movementStart))
				horizontalVelocity = Target.CharBody3D.Velocity.Slide(vertical);
		}
		Target.CharBody3D.Velocity = horizontalVelocity + verticalVelocity;
		}
		else
		{
			Target.ApplyInternalVelocity(Target.CharacterVelocity);
			if(!Current())return;
			Target.CharBody3D.Velocity = Target.CharacterVelocity;
			Target.CharBody3D.MoveAndSlide();
			if(!Current())return;
		}
		// MoveAndSlide removes velocity into blocking surfaces. Keep the
		// authoritative velocity in step with the collision-resolved body or
		// the next tick will keep driving into the wall and jitter at corners.
		// It can also add a moving platform's velocity, so bound the resolved
		// value again before it becomes the next frame's character velocity.
		Target.CharacterVelocity = Target.LimitOwnVelocity(Target.CharBody3D.Velocity);
		Target.CharBody3D.Velocity = Target.CharacterVelocity;
		Target.ApplyInternalVelocity(Target.CharacterVelocity);
		if(!Current())return;

		if (ownerMovementSeconds == null && isOnFloor && Target.IsMoving && !Target.IsClimbing && !Target.IsSitting && !snapshot.Swimming
			&& requestedVelocity.Dot(vertical) <= 0.01f)
		{
			if (Target.TryStepUp(requestedVelocity))
				Target.ApplyInternalVelocity(Target.CharBody3D.Velocity);
		}
	}
}
