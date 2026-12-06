// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Datamodel;
using Polytoria.Shared;
using System;
using System.Threading.Tasks;
using System.Reflection;
using System.Text.Json.Nodes;
using Polytoria.Datamodel.Services;

namespace Polytoria.Tests;

[Collection("GodotGlobalSettings")]
public class DatamodelTest : IDisposable
{
	private readonly bool _previousUseNodes = Globals.UseNodes;
	public World World = null!;

	public DatamodelTest()
	{
		Globals.UseNodes = false;
		World = new();
		World.InitEntry();
		World.Setup();
	}

	public void Dispose()
	{
		try { World.PreDelete(); }
		finally { Globals.UseNodes = _previousUseNodes; }
	}

	[Fact]
	public void BrowserPathIndexTracksDuplicatesReorderRenamesAndSourceChanges()
	{
		var service = new NetworkService { Root = World };
		var resolve = typeof(NetworkService).GetMethod("ResolveHannabonBrowserTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
		Instance? Find(string path) => (Instance?)resolve.Invoke(service, [new JsonObject { ["path"] = path }]);
		var first = World.New<Part>(World.Environment);
		first.Name = "FirstPathProbe";
		var second = World.New<Part>(World.Environment);
		second.Name = "SecondPathProbe";
		first.RobloxSourcePath = second.RobloxSourcePath = "game.Workspace.SharedPathProbe";
		Assert.Same(first, Find("game.Workspace.SharedPathProbe"));
		Assert.Same(first, Find("Workspace.sharedpathprobe"));
		var move = typeof(Instance).GetMethod("InternalMoveChild", BindingFlags.Instance | BindingFlags.NonPublic)!;
		move.Invoke(World.Environment, [second.Name, Array.FindIndex(World.Environment.GetChildren(), child => ReferenceEquals(child, first))]);
		Assert.Same(second, Find("game.Workspace.SharedPathProbe"));
		second.RobloxSourcePath = "game.Workspace.OtherPathProbe";
		Assert.Same(first, Find("game.Workspace.SharedPathProbe"));
		first.RobloxSourcePath = "";
		string oldPath = first.RobloxGetFullName();
		Assert.Same(first, Find(oldPath));
		first.Name = "RenamedPathProbe";
		Assert.Null(Find(oldPath));
		Assert.Same(first, Find(first.RobloxGetFullName()));
		first.Parent = null;
		Assert.Null(Find("game.Workspace.RenamedPathProbe"));
	}

	[Fact]
	public void SetStaticName_ShouldFail()
	{
		Assert.Throws<InvalidOperationException>(() => World.Name = "Should not be possible");
		Assert.Throws<InvalidOperationException>(() => World.Environment.Name = "Should not");
	}

	[Fact]
	public async Task Test_InstanceFunctions()
	{
		var part = World.New<Part>(World.Environment);
		part.Name = "Part1";

		// Test creation
		Assert.Equal("Part1", part.Name);
		Assert.Equal(World.Environment, part.Parent);

		// Test tagging
		part.AddTag("TagTest");
		Assert.Contains("TagTest", part.Tags);
		part.RemoveTag("TagTest");
		Assert.DoesNotContain("TagTest", part.Tags);

		// Part1
		// * Part2
		// * Part3
		var part2 = World.New<Part>();
		part2.Name = "Part2";
		part2.Parent = part;
		part2.AddTag("Tag2");

		var part3 = World.New<Part>();
		part3.Name = "Part3";
		part3.Parent = part;
		part3.AddTag("Tag3");

		Assert.Equal("Part2", part2.Name);
		Assert.Equal(part, part2.Parent);

		// Find child of part2
		Assert.Equal(part2, part.FindChild("Part2"));
		Assert.Equal(part2, await part.WaitChild("Part2"));
		Assert.Equal(part2, part.FindChildByClass("Part"));
		Assert.Equal(part2, part.FindChildWithTag("Tag2"));

		// Check get children with tag2
		Assert.True(part.GetChildrenWithTag("Tag2").SequenceEqual([part2]));

		Assert.Equal(part, part2.FindAncestorByClass("Part"));

		// Check null
		Assert.Null(part.FindChild("DoesntExist"));
		Assert.Null(part.FindChildByClass("Mesh"));
		Assert.Null(part.FindChildWithTag("Tag"));

		part.Delete();
		Assert.True(part.IsDeleted);
		Assert.True(part2.IsDeleted);
		Assert.True(part3.IsDeleted);
	}

	[Fact]
	public async Task WaitChildTimeoutDisconnectsTemporarySignalHandlers()
	{
		Part parent = World.New<Part>();
		Assert.False(parent.ChildAdded.HasConnections);
		Assert.False(parent.Destroying.HasConnections);

		Assert.Null(await parent.WaitChild("NeverAdded", timeoutSec: 0.01f));

		Assert.False(parent.ChildAdded.HasConnections);
		Assert.False(parent.Destroying.HasConnections);
	}

	[Fact]
	public void Test_NameEnforcement()
	{
		// Environment
		// * Part
		// * Part2
		var part = World.New<Part>();
		part.Name = "Part";
		part.Parent = World.Environment;

		var part2 = World.New<Part>();
		part2.Name = "Part";
		part2.Parent = World.Environment;

		// Check name reenforcement
		Assert.Equal("Part", part.Name);
		Assert.Equal("Part2", part2.Name);

		part.Delete();
		part2.Delete();
	}
}
