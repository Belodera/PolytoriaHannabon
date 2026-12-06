// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Datamodel.Services;
using Polytoria.Networking;
using System;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class CharacterModel : Dynamic
{
	internal bool RobloxCharacterPublicationPending { get; set; }
	private bool _robloxStarterCharacterScriptsHydrated;
	[SyncVar(ServerOnly = true)]
	public bool RobloxStarterCharacterScriptsHydrated
	{
		get => _robloxStarterCharacterScriptsHydrated;
		internal set
		{
			if (_robloxStarterCharacterScriptsHydrated == value) return;
			_robloxStarterCharacterScriptsHydrated = value;
			OnPropertyChanged();
		}
	}

	private const float MaximumAnimationSpeed = 4f;
	private CharacterModelStateEnum _currentState = CharacterModelStateEnum.Idle;
	private float _currentSpeed = 1;
	private readonly Dictionary<CharacterModelBlendEnum, float> _blendValues = [];
	private Animator? _animator = null!;

	[ScriptEnum]
	public enum CharacterModelStateEnum
	{
		Idle,
		Walking,
		Running,
		Jumping,
		Climbing
	}

	public enum CharacterModelBlendEnum
	{
		Sitting,
		ToolHoldLeft,
		ToolHoldRight,
		LookX,
		LookY,
	}

	[ScriptProperty, SyncVar(AllowAuthorWrite = true)]
	public CharacterModelStateEnum CurrentState
	{
		get => _currentState;
		set
		{
			if (!Enum.IsDefined(value)) return;
			if (_currentState == value) return;
			_currentState = value;
			OnPropertyChanged();
		}
	}

	[ScriptProperty, SyncVar(AllowAuthorWrite = true, Unreliable = true)]
	public float CurrentSpeed
	{
		get => _currentSpeed;
		set
		{
			if (float.IsNaN(value)) return;
			float next = Math.Clamp(value, -MaximumAnimationSpeed, MaximumAnimationSpeed);
			if (Mathf.IsEqualApprox(_currentSpeed, next)) return;
			_currentSpeed = next;
			RecvSpeedValue(_currentSpeed);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Animator? Animator
	{
		get
		{
			if (_animator != null && _animator.IsDeleted)
			{
				_animator = null!;
			}
			return _animator;
		}
		set => _animator = value;
	}

	private bool _peerReadySubscribed = false;

	public override void Init()
	{
		base.Init();
		if (Root != null && Root.Network != null && NetworkService.CheckAuthority(Root.Network.LocalPeerID, NetworkAuthority))
		{
			_peerReadySubscribed = true;
			Root.Network.PeerPreInit += OnPeerPreInit;
		}
	}

	public override void PreDelete()
	{
		if (_peerReadySubscribed)
		{
			Root.Network.PeerPreInit -= OnPeerPreInit;
		}
		base.PreDelete();
	}

	private void OnPeerPreInit(int id)
	{
		foreach ((CharacterModelBlendEnum blend, float val) in _blendValues)
		{
			RpcId(id, nameof(NetSetBlendValue), (int)blend, val);
		}
	}

	[ScriptMethod]
	public void PlayIdle()
	{
		SetState(CharacterModelStateEnum.Idle);
	}

	[ScriptMethod]
	public void PlayWalk()
	{
		SetState(CharacterModelStateEnum.Walking);
	}

	[ScriptMethod]
	public void PlayRun()
	{
		SetState(CharacterModelStateEnum.Running);
	}

	[ScriptMethod]
	public void PlayJump()
	{
		SetState(CharacterModelStateEnum.Jumping);
	}

	[ScriptMethod]
	public void PlayClimb()
	{
		SetState(CharacterModelStateEnum.Climbing);
	}

	[ScriptMethod]
	public void SetAnimSpeed(float speed)
	{
		CurrentSpeed = speed;
	}

	[ScriptMethod]
	public void SetState(CharacterModelStateEnum newState)
	{
		if (newState != CurrentState)
		{
			CurrentState = newState;
		}
	}

	public void SetBlendValue(CharacterModelBlendEnum blend, float value)
	{
		if (!Enum.IsDefined(blend) || !float.IsFinite(value)) return;
		value = blend is CharacterModelBlendEnum.LookX or CharacterModelBlendEnum.LookY
			? Mathf.Clamp(value, -1f, 1f)
			: Mathf.Clamp(value, 0f, 1f);
		InternalSetBlendValue(blend, value);
		if (HasAuthority)
		{
			Rpc(nameof(NetSetBlendValue), (int)blend, value);
		}
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetSetBlendValue(int blendName, float blendValue)
	{
		InternalSetBlendValue((CharacterModelBlendEnum)blendName, blendValue);
	}

	private void InternalSetBlendValue(CharacterModelBlendEnum blendName, float blendValue)
	{
		if (!Enum.IsDefined(blendName) || !float.IsFinite(blendValue)) return;
		blendValue = blendName is CharacterModelBlendEnum.LookX or CharacterModelBlendEnum.LookY
			? Mathf.Clamp(blendValue, -1f, 1f)
			: Mathf.Clamp(blendValue, 0f, 1f);
		_blendValues[blendName] = blendValue;
		RecvBlendValue(blendName, blendValue);
	}

	public virtual void RecvBlendValue(CharacterModelBlendEnum blendName, float blendValue) { }
	public virtual void RecvSpeedValue(float speedValue) { }

	[ScriptMethod]
	public virtual Dynamic GetAttachment(CharacterAttachmentEnum attachmentEnum)
	{
		throw new NotImplementedException();
	}

	public virtual void ApplyCameraModifier(Camera camera) { }

	[ScriptEnum]
	public enum CharacterAttachmentEnum
	{
		Head,
		UpperTorso,
		LowerTorso,
		ShoulderLeft,
		ShoulderRight,
		ElbowLeft,
		ElbowRight,
		HandLeft,
		HandRight,
		LegLeft,
		LegRight,
		KneeLeft,
		KneeRight,
		FootLeft,
		FootRight
	}
}
