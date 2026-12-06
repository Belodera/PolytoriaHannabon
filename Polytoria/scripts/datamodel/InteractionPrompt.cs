// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Networking;
using Polytoria.Networking.RateLimiters;
using Polytoria.Scripting;
using Polytoria.Shared;
using System.Runtime.CompilerServices;


namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class InteractionPrompt : Dynamic
{
	public const string PromptScenePath = "res://scenes/datamodel/InteractionPrompt.tscn";

	private Physical? _parent = null!;

	private bool _hiddenByServer = false;

	private bool _enabled = true;
	private bool _inUse;
	[Editable, ScriptProperty, SyncVar(ServerOnly = true)]
	public bool InUse
	{
		get => _inUse;
		set
		{
			if (_inUse == value) return;
			_inUse = value;
			OnPropertyChanged();
		}
	}
	private float _maxDistance = 10.0f;
	private bool _requireFacing = true;
	private float _losThreshold = 0.5f;
	private float _activationTime = 0.5f;
	private string _title = "Interact";
	private string _subtitle = "[color=#a3a3a3]Subtitle[/color]";
	private RobloxEnumItem _robloxDialogPurpose = new("DialogPurpose", "Quest", 0);
	private RobloxEnumItem _robloxDialogTone = new("DialogTone", "Neutral", 0);


	private float _scale = 1f;

	private RichTextLabel _titleNode = null!;
	private RichTextLabel _subtitleNode = null!;

	private bool _useParentForVisibility = false;

	private Node3D _prompt = null!;
	private AnimationPlayer _animPlayer = null!;
	private TextureProgressBar _progressBar = null!;

	private float _progress = 0.0f;

	private bool _inRange = false;
	private bool _isMouseOverParent = false;
	private float _timeSpentActivating = 0.0f;

	private List<Player> _hiddenFor = [];

	private bool _hideByDefault = false;

	private UIModeEnum _uiMode = UIModeEnum.Default;

	private List<GUI3D> _gui3Ds = new();
	private bool? _lastPresentationVisible;
	private readonly ConditionalWeakTable<Player, SlidingWindowRateLimiter> _interactionRateLimiters = [];

	[Editable, ScriptLegacyProperty("Purpose")]
	public RobloxEnumItem RobloxDialogPurpose
	{
		get => _robloxDialogPurpose;
		set { _robloxDialogPurpose = value ?? new("DialogPurpose", "Quest", 0); ApplyRobloxDialogPresentation(); OnPropertyChanged(); }
	}
	[Editable]
	public int RobloxDialogPurposeValue
	{
		get => RobloxDialogPurpose.Value;
		set => RobloxDialogPurpose = new("DialogPurpose", value switch { 1 => "Help", 2 => "Shop", _ => "Quest" }, value);
	}
	[Editable, ScriptLegacyProperty("Tone")]
	public RobloxEnumItem RobloxDialogTone
	{
		get => _robloxDialogTone;
		set { _robloxDialogTone = value ?? new("DialogTone", "Neutral", 0); ApplyRobloxDialogPresentation(); OnPropertyChanged(); }
	}
	[Editable]
	public int RobloxDialogToneValue
	{
		get => RobloxDialogTone.Value;
		set => RobloxDialogTone = new("DialogTone", value switch { 1 => "Friendly", 2 => "Enemy", _ => "Neutral" }, value);
	}

	private void ApplyRobloxDialogPresentation()
	{
		Color tone = RobloxDialogTone.Value switch
		{
			1 => new Color(0.55f, 1f, 0.62f),
			2 => new Color(1f, 0.48f, 0.48f),
			_ => Colors.White,
		};
		if (_titleNode != null) _titleNode.Modulate = tone;
		if (_prompt != null)
		{
			Sprite3D? sprite = _prompt.GetNodeOrNull<Sprite3D>("Sprite3D");
			if (sprite != null) sprite.Modulate = tone;
		}
	}

	[Editable, ScriptProperty]
	public UIModeEnum UIMode
	{
		get => _uiMode;
		set
		{
			_uiMode = value;
			if (_prompt != null && GodotObject.IsInstanceValid(_prompt))
				_prompt.GetNode<Sprite3D>("Sprite3D").Visible = _uiMode == UIModeEnum.Default;
			_gui3Ds.Clear();
			foreach (var child in GetChildren())
			{
				if (child is GUI3D)
				{
					_gui3Ds.Add((GUI3D)child);
				}
			}
			OnPropertyChanged();
		}
	}


	[Editable, ScriptProperty, DefaultValue(true)]
	public bool Enabled
	{
		get => _enabled;
		set
		{
			_enabled = value;
			if (!value && _timeSpentActivating > 0f)
			{
				_timeSpentActivating = 0f;
				_progress = 0f;
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool HideByDefault
	{
		get => _hideByDefault;
		set
		{
			_hideByDefault = value;
			_hiddenByServer = _hideByDefault;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue("Interact")]
	public string Title
	{
		get => _title;
		set
		{
			_title = value ?? "";
			if (_titleNode != null) _titleNode.Text = _title;
			OnPropertyChanged();
		}
	}


	[Editable, ScriptProperty, DefaultValue("[color=#a3a3a3]Subtitle[/color]")]
	public string Subtitle
	{
		get => _subtitle;
		set
		{
			_subtitle = value ?? "";
			if (_subtitleNode != null) _subtitleNode.Text = _subtitle;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(1f)]
	public float Scale
	{
		get => _scale;
		set
		{
			if (!float.IsFinite(value)) return;
			_scale = value;
			ApplyPromptScale();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, ScriptLegacyProperty("MaxActivationDistance"), DefaultValue(10.0f)]
	public float MaxDistance
	{
		get => _maxDistance;
		set
		{
			if (!float.IsFinite(value)) return;
			_maxDistance = Math.Max(0f, value);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0.5f)]
	public float LineOfSightThreshold
	{
		get => _losThreshold;
		set
		{
			if (!float.IsFinite(value)) return;
			_losThreshold = Math.Clamp(value, -1f, 1f);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0.5f)]
	public float ActivationTime
	{
		get => _activationTime;
		set
		{
			if (!float.IsFinite(value)) return;
			_activationTime = Math.Max(0f, value);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool UseParentForVisibility
	{
		get => _useParentForVisibility;
		set
		{
			_useParentForVisibility = value;
			OnPropertyChanged();
		}
	}



	[Editable, ScriptProperty, DefaultValue(true)]
	public bool RequireFacing
	{
		get => _requireFacing;
		set
		{
			_requireFacing = value;
			OnPropertyChanged();
		}
	}


	[ScriptProperty]
	public Player[] HiddenFor
	{
		get => _hiddenFor.ToArray();
		set
		{
			_hiddenFor = [.. value];
			OnPropertyChanged();
		}
	}

	[ScriptProperty, NoSync]
	public float Progress
	{
		get => _progress;
		set
		{
			_progress = value;
			//OnPropertyChanged();
		}
	}


	public bool CheckCanInteract()
	{
		if (_hiddenByServer || (RobloxSourceClass == "Dialog" && InUse))
		{
			return false;
		}
		if (_inRange)
		{
			if (_requireFacing)
			{
				return IsFacingPrompt();
			}
			else
			{
				return true;
			}
		}
		return false;
	}

	internal bool CanRobloxClick(Player player)
	{
		return _enabled && !_hiddenByServer && !_hiddenFor.Contains(player) &&
			player.GetGlobalPosition().DistanceTo(GetGlobalPosition()) <= _maxDistance;
	}

	internal void InvokeRobloxClick(Player player)
	{
		if (RobloxSourceClass != "ClickDetector" || !CanRobloxClick(player)) return;
		Interacted.Invoke(player);
		RpcId(1, nameof(NetInvokeRobloxClick), player.NetworkedObjectID);
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetInvokeRobloxClick(string playerId)
	{
		if (RobloxSourceClass != "ClickDetector") return;
		Player? player = ResolveRequestPlayer(playerId);
		if (player == null || !CanRobloxClick(player) || !CanAcceptRemoteInteraction(player)) return;
		Interacted.Invoke(player);
	}

	public bool IsFacingPrompt()
	{
		if (Root.Environment.CurrentCamera == null)
		{
			return false;
		}
		var playerTransform = Root.Environment.CurrentCamera.GetGlobalTransform();
		var targetF = -playerTransform.Basis.Z;
		var direction = (_prompt.GlobalTransform.Origin - playerTransform.Origin).Normalized();
		return targetF.Dot(direction) >= _losThreshold;
	}


	public void OnMouseEnterParent()
	{
		_isMouseOverParent = true;
	}

	public void OnMouseExitParent()
	{
		_isMouseOverParent = false;
	}

	public override void EnterTree()
	{
		if (Parent is Physical phy)
		{
			_parent = phy;
			phy.MouseEnter.Connect(OnMouseEnterParent);
			phy.MouseExit.Connect(OnMouseExitParent);
		}
		base.EnterTree();
	}

	public override void ExitTree()
	{
		_robloxPromptHolds.Clear();
		_expiredRobloxPromptHolds.Clear();
		_parent?.MouseEnter.Disconnect(OnMouseEnterParent);
		_parent?.MouseExit.Disconnect(OnMouseExitParent);
		_parent = null;
		base.ExitTree();
	}

	public override Node CreateGDNode()
	{
		_prompt = Globals.CreateInstanceFromScene<Node3D>(PromptScenePath);
		_animPlayer = _prompt.GetNode<AnimationPlayer>("AnimPlay");
		_progressBar = _prompt.GetNode<TextureProgressBar>("SV/Control/Pivot/Key/TextureProgressBar");
		return _prompt;
	}

	public override void Init()
	{
		_titleNode = _prompt.GetNode<RichTextLabel>("SV/Control/Pivot/Text/Layout/Title");
		_subtitleNode = _prompt.GetNode<RichTextLabel>("SV/Control/Pivot/Text/Layout/Subtitle");
		_titleNode.Text = _title;
		_subtitleNode.Text = _subtitle;
		ApplyRobloxDialogPresentation();
		base.Init();
		ApplyPromptScale();
		SetProcess(true);
	}

	private void ApplyPromptScale()
	{
		if (_prompt == null || !GodotObject.IsInstanceValid(_prompt)) return;
		Vector3 scale = new(_scale, _scale, _scale);
		if (_prompt.Scale != scale) _prompt.Scale = scale;
	}

	public override void Process(double delta)
	{
		if (Root.SessionType != World.SessionTypeEnum.Client)
		{
			if (RobloxSourceClass == "ProximityPrompt") ValidateRobloxPromptHolds(delta);
			return;
		}
		if (!Root.IsLoaded) return;
		if (RobloxSourceClass == "ProximityPrompt")
		{
			ProcessRobloxProximityPrompt(delta, Root.Players.LocalPlayer);
			return;
		}
		Player? localPlayer = Root.Players.LocalPlayer;
		_inRange = localPlayer != null && localPlayer.GetGlobalPosition().DistanceSquaredTo(GetGlobalPosition()) <= _maxDistance * _maxDistance;
		bool promptVisible = _inRange && _enabled && !(RobloxSourceClass == "Dialog" && InUse) && !_hiddenByServer
			&& (!_useParentForVisibility || _isMouseOverParent);
		if (_prompt.Visible != promptVisible) _prompt.Visible = promptVisible;
		if (_lastPresentationVisible != promptVisible)
		{
			_lastPresentationVisible = promptVisible;
			if (_uiMode == UIModeEnum.GUI3D)
			{
				foreach (GUI3D gui3d in _gui3Ds)
				{
					if (gui3d.GDNode is Node3D node && GodotObject.IsInstanceValid(node) && node.Visible != promptVisible)
						node.Visible = promptVisible;
				}
			}
		}

		base.Process(delta);

		if (_hiddenByServer)
		{
			return;
		}

		if (Input.IsActionPressed("interact"))
		{
			if (CheckCanInteract() && _enabled)
			{
				if (_timeSpentActivating == 0.0f)
				{
					_animPlayer.Play("InputStart");
				}
				_timeSpentActivating += (float)delta;

				if (_timeSpentActivating >= _activationTime)
				{
					_timeSpentActivating = 0.0f;
					_animPlayer.Play("InputEnd");
					Interacted.Invoke(Root.Players.LocalPlayer);
					RpcId(1, nameof(TriggerInteracted));
					if (_activationTime <= 0.1)
					{
						// Kind-of weird, silly solution, but this prevents the server from being spammed with requests from a client if the activation time is instant
						// Hate it? Blame JewelEyed <3
						if (Root.Players.LocalPlayer != null)
						{
							_timeSpentActivating = -Math.Max((Root.Players.LocalPlayer.NetworkPing / 1000f), 0.1f);
						}
					}
				}
			}
		}
		else
		{
			if (_timeSpentActivating > 0.0f)
			{
				_timeSpentActivating = 0.0f;
				_animPlayer.Play("InputEnd");
			}

		}
		_progress = _activationTime <= 0f ? 0f : _timeSpentActivating / _activationTime;
		float progressPercent = _progress * 100f;
		if (_progressBar.Value != progressPercent) _progressBar.Value = progressPercent;
	}

	[ScriptMethod]
	public void HideFor(Player plr)
	{
		_hiddenFor.Add(plr);
		RpcId(plr.PeerID, nameof(HideRPC));
	}

	[ScriptMethod]
	public void ShowFor(Player plr)
	{
		_hiddenFor.Remove(plr);
		RpcId(plr.PeerID, nameof(ShowRPC));
	}


	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void HideRPC()
	{
		if (_prompt.Visible) _prompt.Visible = false;
		_hiddenByServer = true;
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void ShowRPC()
	{
		_hiddenByServer = false;
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void TriggerInteracted()
	{
		Player? p = Root.Network.IsServer ? Root.Players.GetPlayerFromPeerID(RemoteSenderId) : null;
		if (RobloxSourceClass == "Dialog" && InUse) return;
		if (p == null || !IsInteractionRequestValid(p.GetGlobalPosition().DistanceTo(GetGlobalPosition()),
			_maxDistance, _enabled, _hiddenByServer, _hiddenFor.Contains(p)) || !CanAcceptRemoteInteraction(p)) return;
		if (RobloxSourceClass == "ProximityPrompt")
		{
			DispatchRobloxPrompt(p, "prompt.trigger");
			return;
		}
		Interacted.Invoke(p);
	}

	private Player? ResolveRequestPlayer(string playerId)
	{
		if (Root.GetNetObjectFromID(playerId) is not Player player) return null;
		if (Root.Network.IsServer && (RemoteSenderId <= 1 || player.PeerID != RemoteSenderId
			|| Root.Players.GetPlayerFromPeerID(RemoteSenderId) != player)) return null;
		return player;
	}

	internal static bool IsInteractionRequestValid(float distance, float maxDistance,
		bool enabled, bool hidden, bool hiddenForPlayer) =>
		enabled && !hidden && !hiddenForPlayer && float.IsFinite(distance)
		&& float.IsFinite(maxDistance) && distance >= 0f && distance <= maxDistance;

	private bool CanAcceptRemoteInteraction(Player player) =>
		!Root.Network.IsServer || _interactionRateLimiters.GetValue(player,
			static _ => new SlidingWindowRateLimiter(10, TimeSpan.FromSeconds(1))).TryAccept();

	[ScriptProperty] public PTSignal<Player> Interacted { get; private set; } = new();
	[ScriptLegacyProperty("MouseClick")] public PTSignal<Player> RobloxMouseClick => Interacted;

	[ScriptEnum("UIMode")]
	public enum UIModeEnum
	{
		Default,
		GUI3D
	}
}
