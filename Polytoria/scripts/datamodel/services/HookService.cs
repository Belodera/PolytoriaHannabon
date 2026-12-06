// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Scripting;
using System;

namespace Polytoria.Datamodel.Services;

// NOTE: Godot doesn't pass deltatime to the FramePreDraw or FramePostDraw
// signals, so we have to grab it manually using Node.GetProcessDeltaTime()
[Static("Hooks"), ExplorerExclude, SaveIgnore]
public sealed partial class HookService : Instance
{
	[ScriptProperty]
	public PTSignal<double> Updated { get; private set; } = new();
	[ScriptProperty]
	public PTSignal<double> PreRendered { get; private set; } = new();
	[ScriptProperty]
	public PTSignal<double> PostRendered { get; private set; } = new();
	[ScriptProperty]
	public PTSignal<double> PhysicsUpdated { get; private set; } = new();
	[ScriptLegacyProperty("Heartbeat")] public PTSignal<double> RobloxHeartbeat { get; private set; } = new();
	[ScriptLegacyProperty("RenderStepped")] public PTSignal<double> RobloxRenderStepped => PreRendered;
	[ScriptLegacyProperty("PreRender")] public PTSignal<double> RobloxPreRender => PreRendered;
	[ScriptLegacyProperty("Stepped")] public PTSignal<double, double> RobloxStepped { get; private set; } = new();
	[ScriptLegacyProperty("PreSimulation")] public PTSignal<double> RobloxPreSimulation { get; } = new();
	[ScriptLegacyProperty("PostSimulation")] public PTSignal<double> RobloxPostSimulation { get; } = new();
	private double _robloxPhysicsElapsed;
	private RobloxHeartbeatPhase? _robloxHeartbeatPhase;

	// SessionType distinguishes the game runtime from editor sessions. Both an
	// authoritative room and a connected client use Client there; networking
	// owns the Roblox execution-side contract.
	[ScriptLegacyMethod("IsClient")] public bool RobloxIsClient() => !Root.Network.IsServer;
	[ScriptLegacyMethod("IsServer")] public bool RobloxIsServer() => Root.Network.IsServer;
	[ScriptLegacyMethod("IsStudio")] public bool RobloxIsStudio() => Root.SessionType == World.SessionTypeEnum.Creator ||
		(Root.IsLocalTest && string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("HANNABON_SERVER_BUNDLE_SHA256")));
	[ScriptLegacyMethod("IsRunning")] public bool RobloxIsRunning() => Root.SessionType == World.SessionTypeEnum.Client;
	[ScriptLegacyMethod("IsEdit")] public bool RobloxIsEdit() => Root.SessionType == World.SessionTypeEnum.Creator;

	public override void Init()
	{
		base.Init();
		SetProcess(true);
		SetPhysicsProcess(true);
	}

	public override void Ready()
	{
		// Keep native Hooks.Updated/PhysicsUpdated unchanged. Roblox Heartbeat
		// follows physics movement, and Stepped carries both elapsed time and dt.
		_robloxHeartbeatPhase = new RobloxHeartbeatPhase
		{
			Name = "RobloxHeartbeatPhase", ProcessPhysicsPriority = 1000,
			Dispatch = RobloxAfterPhysics
		};
		GDNode.AddChild(_robloxHeartbeatPhase);
		_robloxHeartbeatPhase.SetPhysicsProcess(true);
		RenderingServer.FramePreDraw += OnFramePreDraw;
		RenderingServer.FramePostDraw += OnFramePostDraw;
		base.Ready();
	}

	public override void PreDelete()
	{
		if (GodotObject.IsInstanceValid(_robloxHeartbeatPhase))
		{
			_robloxHeartbeatPhase!.Dispatch = null;
			_robloxHeartbeatPhase.SetPhysicsProcess(false);
			_robloxHeartbeatPhase.QueueFree();
		}
		_robloxHeartbeatPhase = null;
		RenderingServer.FramePreDraw -= OnFramePreDraw;
		RenderingServer.FramePostDraw -= OnFramePostDraw;
		base.PreDelete();
	}

	public override void Process(double delta)
	{
		Updated.Invoke(delta);
		base.Process(delta);
	}

	public override void PhysicsProcess(double delta)
	{
		_robloxPhysicsElapsed += delta;
		RobloxPreSimulation.Invoke(delta);
		RobloxStepped.Invoke(_robloxPhysicsElapsed, delta);
		PhysicsUpdated.Invoke(delta);
		base.PhysicsProcess(delta);
	}

	internal void RobloxAfterPhysics(double delta)
	{
		RobloxPostSimulation.Invoke(delta);
		RobloxHeartbeat.Invoke(delta);
	}

	private void OnFramePreDraw()
	{
		if (!GodotObject.IsInstanceValid(GDNode)) return;
		PreRendered.Invoke(GDNode.GetProcessDeltaTime());
	}

	private void OnFramePostDraw()
	{
		if (!GodotObject.IsInstanceValid(GDNode)) return;
		PostRendered.Invoke(GDNode.GetProcessDeltaTime());
	}
}

internal sealed partial class RobloxHeartbeatPhase : Node
{
	internal Action<double>? Dispatch;
	public override void _PhysicsProcess(double delta) => Dispatch?.Invoke(delta);
}
