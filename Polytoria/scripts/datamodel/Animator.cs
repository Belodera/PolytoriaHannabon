// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using MemoryPack;
using Polytoria.Attributes;
using Polytoria.Datamodel.Resources;
using Polytoria.Networking;
using Polytoria.Shared;
using Polytoria.Utils;
using System.Collections.Generic;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class Animator : Instance
{
	public AnimationTree AnimationTree = null!;
	internal AnimationPlayer AnimPlay => AnimationTree.GetNode<AnimationPlayer>(AnimationTree.AnimPlayer);

	private AnimationNodeBlendTree _blendTreeRoot = null!;
	private AnimationNodeBlendTree _blendTree = null!;
	private AnimationNodeBlend2? _dynBlend = null!;
	private AnimationNodeStateMachine _dynTrack = null!;
	private AnimationNodeStateMachinePlayback _dynPlayback = null!;
	private const string DynBlendPath = "parameters/DynBlend/blend_amount";
	private float _targetDynBlendValue = 0f;
	public HashSet<string> AnimationList = [];
	public Dictionary<string, MeshAnimationAsset> AnimationAssetList = [];
	private readonly List<(MeshAnimationAsset Asset, System.Action<Resource> Handler)> _animationAssetHandlers = [];

	private string _lastNodeName = null!;
	private string _lastNodeNameInDynState = null!;
	private bool _hasDynBlend = false;

	private string? _currentOneShot;
	private string? _pendingOneShot;

	private string _currentAnimation = "";
	private long _playbackGeneration;
	private bool _queuePostAnimationImport = false;
	private readonly HashSet<string> _impluseOneShots = [];
	private int _customAnimCounter = 0;

	public float BlendSpeed = 10f;

	[SyncVar]
	public bool AutoInit { get; set; } = true;

	[ScriptProperty, SyncVar]
	public string CurrentAnimation
	{
		get => _currentAnimation;
		set
		{
			string oldA = _currentAnimation;
			_currentAnimation = value;

			if (oldA != _currentAnimation)
			{
				if (_currentAnimation == "")
				{
					// Stop animation if is empty
					InternalStopAnimation();
				}
				else
				{
					// Play new animation
					InternalPlayAnimation(_currentAnimation);
				}
			}
			OnPropertyChanged();
		}
	}

	public override Node CreateGDNode()
	{
		return Globals.LoadNetworkedObjectScene(ClassName)!;
	}

	public override void Init()
	{
		if (HasAuthority)
		{
			Root?.Network?.PeerPreInit += OnPeerPreInit;
		}

		SetProcess(true);
		base.Init();
	}

	public override void Ready()
	{
		base.Ready();
		if (AutoInit)
		{
			AnimatorInit();
		}
		if (_queuePostAnimationImport)
		{
			PostAnimationImport();
		}
	}

	private void OnPeerPreInit(int peerID)
	{
		List<AnimationKeyVal> idPair = [];
		foreach (var (animKey, asset) in AnimationAssetList)
		{
			idPair.Add(new() { Key = animKey, ID = asset.NetworkedObjectID });
		}
		RpcId(peerID, nameof(NetRecvAnimationAssets), SerializeUtils.Serialize<AnimationKeyVal[]>([.. idPair]));
	}

	public override void PreDelete()
	{
		Root?.Network?.PeerPreInit -= OnPeerPreInit;
		foreach (var (asset, handler) in _animationAssetHandlers)
		{
			asset.ResourceLoaded -= handler;
			asset.UnlinkFrom(this);
		}
		_animationAssetHandlers.Clear();
		AnimationAssetList.Clear();
		AnimationList.Clear();
		base.PreDelete();
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvAnimationAssets(byte[] raw)
	{
		AnimationKeyVal[] idPair = SerializeUtils.Deserialize<AnimationKeyVal[]>(raw) ?? [];
		foreach (var kv in idPair)
		{
			NetImportAnimAsset(kv.Key, kv.ID);
		}
	}

	internal void AnimatorInit()
	{
		AnimationTree ??= GDNode.GetNode<AnimationTree>("AnimationTree");
		// Get the TreeRoot
		if (AnimationTree.TreeRoot is not AnimationNodeBlendTree tree)
		{
			tree = new AnimationNodeBlendTree();
			AnimationTree.TreeRoot = tree;
		}

		_blendTreeRoot = tree;

		if (_blendTreeRoot.HasNode("DynBlend"))
		{
			_hasDynBlend = true;
			_dynBlend = (AnimationNodeBlend2)_blendTreeRoot.GetNode("DynBlend");
		}

		if (!_blendTreeRoot.HasNode("DynBlendTree"))
		{
			_blendTree = new();
			_blendTreeRoot.AddNode("DynBlendTree", _blendTree);
			if (_dynBlend != null)
			{
				_blendTreeRoot.ConnectNode("DynBlend", 0, "DynBlendTree");
			}
			else
			{
				_blendTreeRoot.ConnectNode("output", 0, "DynBlendTree");
			}
		}
		else
		{
			_blendTree = (AnimationNodeBlendTree)_blendTreeRoot.GetNode("DynBlendTree");
		}

		if (!_blendTree.HasNode("DynState"))
		{
			_dynTrack = new AnimationNodeStateMachine();
			_blendTree.AddNode("DynState", _dynTrack);
			_blendTree.ConnectNode("output", 0, "DynState");
		}
		else
		{
			_dynTrack = (AnimationNodeStateMachine)_blendTree.GetNode("DynState");
		}

		_dynPlayback = (AnimationNodeStateMachinePlayback)AnimationTree.Get("parameters/DynBlendTree/DynState/playback");
		if (_hasDynBlend)
		{
			_lastNodeName = "DynBlend";
		}
		else
		{
			_lastNodeName = "DynState";
		}

		_lastNodeNameInDynState = "DynState";

		QueuePostAnimationImport();
	}

	public void QueuePostAnimationImport()
	{
		_queuePostAnimationImport = true;
	}

	public void PostAnimationImport()
	{
		if (CurrentAnimation != "")
		{
			InternalPlayAnimation(CurrentAnimation);
		}
	}

	public override void Process(double delta)
	{
		base.Process(delta);
		if (AnimationTree == null || !Node.IsInstanceValid(AnimationTree)) return;

		// Blend controls are optional. One-shot completion tracking must still run
		// for animators whose graph has no DynBlend node.
		if (_dynBlend != null)
		{
			float currentValue = (float)AnimationTree.Get(DynBlendPath);
			float newValue = Mathf.Lerp(currentValue, _targetDynBlendValue, MathUtils.ExpDecay((float)delta, BlendSpeed));
			AnimationTree.Set(DynBlendPath, newValue);
		}

		// Check if pending oneshot became active
		if (_pendingOneShot != null)
		{
			bool isActive = (bool)AnimationTree.Get(_pendingOneShot + "/active");
			if (isActive)
			{
				// it's now active
				_currentOneShot = _pendingOneShot;
				_pendingOneShot = null;
			}
		}

		// Check active oneshot
		if (_currentOneShot != null)
		{
			bool isActive = (bool)AnimationTree.Get(_currentOneShot + "/active");

			// the animation finished or was aborted
			if (!isActive)
			{
				_dynPlayback?.Start("End");
				_targetDynBlendValue = 0f;

				if (_dynBlend != null)
					AnimationTree.Set(DynBlendPath, 0);
				_currentOneShot = null;
			}
		}
	}

	// NOTE: This is disabled until we find a better solution to animations
	//[ScriptMethod]
	public void ImportMeshAnimation(string key, MeshAnimationAsset asset)
	{
		InternalImportMeshAnimation(key, asset);
		if (HasAuthority)
		{
			Rpc(nameof(NetImportAnimAsset), key, asset.NetworkedObjectID);
		}
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private async void NetImportAnimAsset(string key, string animID)
	{
		World? world = Root;
		if (world == null || IsDeleted || string.IsNullOrEmpty(animID)) return;

		MeshAnimationAsset? animAsset = await world.WaitForNetObjectAsync(animID) as MeshAnimationAsset;
		if (IsDeleted || !ReferenceEquals(Root, world) || world.IsDeleted
			|| animAsset == null
			|| !world.NetworkObjects.TryGetValue(animID, out NetworkedObject? currentAsset)
			|| !ReferenceEquals(currentAsset, animAsset))
			return;

		if (AnimationAssetList.TryGetValue(key, out MeshAnimationAsset? existing))
		{
			if (!ReferenceEquals(existing, animAsset))
				PT.PrintWarn("Animation key ", key, " was already imported with another asset");
			return;
		}

		InternalImportMeshAnimation(key, animAsset);
	}

	internal void InternalImportMeshAnimation(string key, MeshAnimationAsset asset)
	{
		if (IsDeleted || string.IsNullOrEmpty(key) || asset == null) return;
		if (AnimationAssetList.TryGetValue(key, out MeshAnimationAsset? existing))
		{
			if (!ReferenceEquals(existing, asset))
				PT.PrintWarn("Animation key ", key, " was already imported with another asset");
			return;
		}

		_customAnimCounter++;
		AnimationLibrary? prevLib = null;
		string internalKey = "custom_" + _customAnimCounter;
		AnimationAssetList.Add(key, asset);
		asset.LinkTo(this);

		// TODO: Untangle this so it allows for delete animation
		System.Action<Resource> handler = (res) =>
		{
			if (!IsCurrentAnimationAssetBinding(key, asset) || !GodotObject.IsInstanceValid(AnimationTree)) return;
			if (res is AnimationLibrary animLib)
			{
				if (prevLib == animLib) return;

				prevLib = animLib;
				AnimPlay.AddAnimationLibrary(internalKey, animLib);
				AnimationTree.AddAnimationLibrary(internalKey, animLib);

				var animList = animLib.GetAnimationList();
				List<string> importedAnim = [];
				foreach (var item in animList)
				{
					Animation anim = animLib.GetAnimation(item);
					PreprocessAnimation(anim);
					string k = key + "/" + item;
					string ik = internalKey + "/" + item;
					importedAnim.Add(k);
					if (asset.AnimationType == MeshAnimationAsset.MeshAnimationTypeEnum.OneShot)
					{
						ImportOneShotAnimationRaw(k, ik);
					}
					else if (asset.AnimationType == MeshAnimationAsset.MeshAnimationTypeEnum.OneShotImpluse)
					{
						ImportOneShotAnimationRaw(k, ik, true);
					}
					else if (asset.AnimationType == MeshAnimationAsset.MeshAnimationTypeEnum.Looped)
					{
						anim.LoopMode = Animation.LoopModeEnum.Linear;
						ImportAnimationRaw(k, ik, Animation.LoopModeEnum.Linear);
					}
					else if (asset.AnimationType == MeshAnimationAsset.MeshAnimationTypeEnum.PingPong)
					{
						anim.LoopMode = Animation.LoopModeEnum.Pingpong;
						ImportAnimationRaw(k, ik, Animation.LoopModeEnum.Pingpong);
					}
					else
					{
						anim.LoopMode = Animation.LoopModeEnum.None;
						ImportAnimationRaw(k, ik, Animation.LoopModeEnum.None);
					}
				}

				// Play animation if newly imported exists
				if (importedAnim.Contains(CurrentAnimation))
				{
					PlayAnimation(CurrentAnimation);
				}
			}
		};
		_animationAssetHandlers.Add((asset, handler));
		asset.ResourceLoaded += handler;
		if (asset.IsResourceLoaded && asset.Resource is { } resource) handler(resource);
		else asset.LoadResource();
	}

	internal bool IsCurrentAnimationAssetBinding(string key, MeshAnimationAsset asset)
		=> !IsDeleted && !asset.IsDeleted
			&& AnimationAssetList.TryGetValue(key, out MeshAnimationAsset? current)
			&& ReferenceEquals(current, asset);

	internal void ImportAnimationRaw(string animationKey, string animationName, Godot.Animation.LoopModeEnum loopMode = Godot.Animation.LoopModeEnum.Linear)
	{
		string filteredAnimKey = animationKey.Replace('/', '_');
		if (_dynTrack.HasNode(filteredAnimKey))
		{
			// already exists
			return;
		}

		AnimationList.Add(animationKey);

		// Create animation node
		AnimationNodeAnimation animationNode = new()
		{
			Animation = animationName,
			LoopMode = loopMode
		};
		_dynTrack.AddNode(filteredAnimKey, animationNode, new Vector2(0, 200));

		// Start -> AnimKey -> End
		_dynTrack.AddTransition("Start", filteredAnimKey, new()
		{
			AdvanceMode = AnimationNodeStateMachineTransition.AdvanceModeEnum.Auto
		});
		_dynTrack.AddTransition(filteredAnimKey, "End", new()
		{
			AdvanceMode = AnimationNodeStateMachineTransition.AdvanceModeEnum.Auto,
			SwitchMode = AnimationNodeStateMachineTransition.SwitchModeEnum.AtEnd,
		});
	}

	internal void ImportOneShotAnimationRaw(string animationKey, string animationName, bool impluse = false)
	{
		string oneshotKey = animationKey.Replace('/', '_') + "_oneshot";
		string animKey = animationKey.Replace('/', '_') + "_anim";
		if (_blendTree.HasNode(oneshotKey) || _blendTree.HasNode(animKey))
		{
			// already exists
			return;
		}
		AnimationList.Add(animationKey);

		AnimationNodeAnimation animationNode = new() { Animation = animationName };

		AnimationNodeBlendTree targetTree = _blendTreeRoot;

		if (!impluse)
		{
			targetTree = _blendTree;
		}
		else
		{
			_impluseOneShots.Add(animationKey);
		}

		// Animation -> OneShot
		AnimationNodeOneShot animationOneShot = new();
		targetTree.AddNode(animKey, animationNode, new Vector2(0, 100));
		targetTree.AddNode(oneshotKey, animationOneShot, new Vector2(100, 100));
		targetTree.ConnectNode(oneshotKey, 1, animKey);

		// Disconnect previous output
		targetTree.DisconnectNode("output", 0);
		if (!impluse)
		{
			// OneShot -> Last node in DynState
			targetTree.ConnectNode(oneshotKey, 0, _lastNodeNameInDynState);
		}
		else
		{
			// OneShot -> Last node
			targetTree.ConnectNode(oneshotKey, 0, _lastNodeName);
		}
		// Oneshot -> output
		targetTree.ConnectNode("output", 0, oneshotKey);

		Godot.Animation anim = AnimationTree.GetAnimation(animationName);
		animationOneShot.FilterEnabled = true;

		// Filter only nodes that have at least one track with more than 1 key
		for (int i = 0; i < anim.GetTrackCount(); i++)
		{
			if (anim.TrackGetKeyCount(i) > 1)
			{
				animationOneShot.SetFilterPath(anim.TrackGetPath(i), true);
			}
		}

		if (impluse)
		{
			_lastNodeName = oneshotKey;
		}
		else
		{
			_lastNodeNameInDynState = oneshotKey;
		}
	}

	private static void PreprocessAnimation(Animation anim)
	{
		// Get all track paths in the animation
		for (int i = anim.GetTrackCount() - 1; i >= 0; i--)
		{
			string trackPath = anim.TrackGetPath(i);
			Animation.TrackType trackType = anim.TrackGetType(i);

			if (trackType != Animation.TrackType.Position3D &&
				trackType != Animation.TrackType.Rotation3D &&
				trackType != Animation.TrackType.Scale3D)
			{
				// Remove non-transform tracks
				anim.RemoveTrack(i);
				continue;
			}

			if (!trackPath.Contains("Skeleton3D:"))
			{
				// Remove tracks that don't target skeleton bones
				anim.RemoveTrack(i);
			}
		}
	}

	internal void SetTrackEnabled(string trackName, bool enabled)
	{
		string[] anims = AnimationTree.GetAnimationList();
		foreach (string animName in anims)
		{
			Godot.Animation anim = AnimationTree.GetAnimation(animName);
			for (int i = 0; i < anim.GetTrackCount(); i++)
			{
				string path = anim.TrackGetPath(i).ToString();
				if (path.Contains(trackName))
				{
					anim.TrackSetEnabled(i, enabled);
				}
			}
		}
	}

	[ScriptMethod]
	public void PlayAnimation(string animationKey)
	{
		InternalPlayAnimation(animationKey);

		if (HasAuthority)
		{
			Rpc(nameof(NetPlayAnimation), animationKey);
		}
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetPlayAnimation(string animationKey)
	{
		InternalPlayAnimation(animationKey);
	}

	private void InternalPlayAnimation(string animationKey)
	{
		if (CurrentAnimation != animationKey)
		{
			CurrentAnimation = animationKey;
			return;
		}
		if (string.IsNullOrEmpty(animationKey)) return;
		if (!GodotObject.IsInstanceValid(_dynPlayback) || !GodotObject.IsInstanceValid(_dynTrack)) return;
		long generation = ++_playbackGeneration;
		string filteredAnimKey = animationKey.Replace('/', '_');

		AbortCurrentOneShot();

		_dynPlayback.Stop();

		// Call on next frame, wait for stop to run properly
		Callable.From(() =>
		{
			if (IsDeleted || generation != _playbackGeneration
				|| !GodotObject.IsInstanceValid(_dynTrack) || !GodotObject.IsInstanceValid(_dynPlayback)) return;
			if (_dynTrack.HasNode(filteredAnimKey))
			{
				_dynPlayback.Start(filteredAnimKey);
			}
			_targetDynBlendValue = 1;
		}).CallDeferred();
	}

	[ScriptMethod]
	public void PlayOneShotAnimation(string animationKey)
	{
		Rpc(nameof(NetPlayOneShotAnimation), animationKey);
	}

	[NetRpc(AuthorityMode.Authority, CallLocal = true, TransferMode = TransferMode.Reliable)]
	private async void NetPlayOneShotAnimation(string animationKey)
	{
		if (!AnimationList.Contains(animationKey)) { return; }
		string filteredAnimKey = animationKey.Replace('/', '_');

		string oneshotPath = "parameters/" + filteredAnimKey + "_oneshot";
		if (!_impluseOneShots.Contains(animationKey))
		{
			// Non impluse animation
			oneshotPath = "parameters/DynBlendTree/" + filteredAnimKey + "_oneshot";
		}
		_dynPlayback.Start("End");

		_targetDynBlendValue = 1;
		AbortCurrentOneShot();

		AnimationTree.Set(oneshotPath + "/request", (int)AnimationNodeOneShot.OneShotRequest.Fire);

		_pendingOneShot = oneshotPath;
	}

	[ScriptMethod]
	public void StopAnimation()
	{
		// If dynblend value is already none, return
		if (_targetDynBlendValue == 0 && CurrentAnimation.Length == 0) return;
		InternalStopAnimation();

		if (HasAuthority)
		{
			Rpc(nameof(NetStopAnimation));
		}
	}

	[ScriptMethod]
	public void StopOneShotAnimation()
	{
		AbortCurrentOneShot();

		if (HasAuthority)
		{
			Rpc(nameof(NetAbortOneShot));
		}
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetStopAnimation()
	{
		InternalStopAnimation();
	}


	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetAbortOneShot()
	{
		AbortCurrentOneShot();
	}

	private void InternalStopAnimation()
	{
		_playbackGeneration++;
		CurrentAnimation = "";
		// Stop Dyn playback & Reset blend value to zero
		_targetDynBlendValue = 0;
	}

	private void AbortCurrentOneShot()
	{
		string? current = _currentOneShot;
		string? pending = _pendingOneShot;
		_currentOneShot = null;
		_pendingOneShot = null;
		if (!GodotObject.IsInstanceValid(AnimationTree)) return;
		if (current != null)
			AnimationTree.Set(current + "/request", (int)AnimationNodeOneShot.OneShotRequest.Abort);
		if (pending != null && pending != current)
			AnimationTree.Set(pending + "/request", (int)AnimationNodeOneShot.OneShotRequest.Abort);
	}

	// We need this for now since memory pack doesn't like dictionaries in release builds
	[MemoryPackable]
	public partial class AnimationKeyVal
	{
		public string Key { get; set; } = "";
		public string ID { get; set; } = "";
	}
}
