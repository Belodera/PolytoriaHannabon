// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Client.UI;
using Polytoria.Client.UI.Purchases;
using Polytoria.Client.WebAPI;
using Polytoria.Networking;
using Polytoria.Schemas.API;
using Polytoria.Scripting;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace Polytoria.Datamodel.Services;

[Static("Purchases"), ExplorerExclude, SaveIgnore]
public sealed partial class PurchasesService : Instance
{
	private readonly PTHttpClient _client = new();
	private readonly Dictionary<string, PurchaseRequest> _pendingPurchases = [];
	private readonly HashSet<Player> _pendingPlayers = [];
	private readonly HashSet<TaskCompletionSource<bool>> _processingPurchases = [];
	private bool _closing;
	private string _currentPurchaseRef = "";
	private long _purchasePromptGeneration;
	private long _uiBindingGeneration;
	private int _currentExpectedPrice = 0;
	private UIPurchasePrompt? _purchasePrompt;

	[ScriptLegacyProperty("PromptProductPurchaseFinished")]
	public PTSignal<Player, int, bool> RobloxProductPurchaseFinished { get; private set; } = new();
	[ScriptLegacyProperty("PromptPurchaseFinished")]
	public PTSignal<Player, int, bool> RobloxPurchaseFinished => RobloxProductPurchaseFinished;

	[ScriptLegacyMethod("PlayerHasPass")]
	public Task<bool> RobloxPlayerHasPass(Player player, int passID)
	{
		// A Roblox pass ID is not a Polytoria store ID. Legacy worlds have no
		// authenticated local entitlement catalog, so fail closed without egress.
		return Task.FromResult(false);
	}

	[ScriptLegacyMethod("GetProductInfo")]
	public ScriptSharedTable RobloxGetProductInfo(int assetID, object? _ = null)
	{
		ScriptSharedTable result = new();
		result.SharedDict["AssetId"] = assetID;
		result.SharedDict["ProductId"] = assetID;
		result.SharedDict["Name"] = $"Asset {assetID}";
		// Same neutral metadata shape as the Zoetrope oracle. No purchase or
		// ownership is fabricated when the platform has no catalog metadata.
		result.SharedDict["Description"] = "";
		result.SharedDict["PriceInRobux"] = 0;
		result.SharedDict["IsForSale"] = false;
		return result;
	}

	[ScriptLegacyMethod("PromptProductPurchase")]
	public void RobloxPromptProductPurchase(Player player, int assetID) => RobloxProductPurchaseFinished.Invoke(player, assetID, false);
	[ScriptLegacyMethod("PromptPurchase")]
	public void RobloxPromptPurchase(Player player, int assetID) => RobloxPurchaseFinished.Invoke(player, assetID, false);

	public override void Init()
	{
		if (Root.IsLoaded)
		{
			OnGameReady();
		}
		else
		{
			Root.Loaded.Once(OnGameReady);
		}

		SetProcess(true);
		base.Init();
	}

	private async void OnGameReady()
	{
		if (IsDeleted || Root == null || Root.Network.IsServer || Root.CoreUI == null) return;
		long generation = ++_uiBindingGeneration;
		CoreUIRoot? root = await Root.CoreUI.WaitRoot();
		if (root == null || IsDeleted || generation != _uiBindingGeneration || Root == null
			|| !GodotObject.IsInstanceValid(root)) return;
		_purchasePrompt = root.PurchasePrompt;
		_purchasePrompt?.Requested += OnPurchasePromptRequested;
	}

	public override void PreDelete()
	{
		_closing = true;
		_purchasePromptGeneration++;
		_uiBindingGeneration++;
		_purchasePrompt?.Requested -= OnPurchasePromptRequested;
		// Clear ownership before waking callers, which may synchronously try
		// another prompt while InvokeDeleted has not yet set IsDeleted.
		List<TaskCompletionSource<bool>> pending = [.. _processingPurchases];
		foreach (var request in _pendingPurchases.Values) pending.Add(request.TaskSource);
		_processingPurchases.Clear();
		_pendingPurchases.Clear();
		_pendingPlayers.Clear();
		foreach (var completion in pending) completion.TrySetResult(false);
		base.PreDelete();
	}

	private void OnPurchasePromptRequested(bool accepted)
	{
		SendPurchaseRes(accepted);
	}

	public override void Process(double delta)
	{
		if (Root != null && Root.Network.IsServer)
		{
			CleanupExpiredPurchases();
		}
		base.Process(delta);
	}

	[ScriptMethod]
	public async Task<bool> PromptAsync(Player player, int assetID)
	{
		ServerGuard();
		if (!IsCurrentPurchaseSession(player)) return false;
		if (_pendingPlayers.Contains(player)) return false;

		string refID = Guid.NewGuid().ToString();
		TaskCompletionSource<bool> tcs = new();

		_pendingPurchases[refID] = new()
		{
			ReferenceId = refID,
			Player = player,
			AssetID = assetID,
			TaskSource = tcs,
			Timestamp = DateTime.Now
		};

		_pendingPlayers.Add(player);

		RpcId(player.PeerID, nameof(NetRecvPurchase), assetID, refID);

		return await tcs.Task;
	}

	internal bool IsCurrentPurchaseSession(Player? player) => !_closing && !IsDeleted && player != null
		&& !player.IsDeleted && Root?.Network is NetworkService network && network.IsCurrentPlayerSession(player);

	[ScriptLegacyMethod("Prompt")]
	public async void LegacyPrompt(Player player, int assetID, PTCallback callback)
	{
		ServerGuard();
		bool result;
		try
		{
			result = await PromptAsync(player, assetID);
		}
		catch
		{
			callback.Invoke(false, "Purchase processing failed");
			return;
		}
		callback.Invoke(result, "Purchase processed");
	}

	[ScriptMethod]
	public async Task<bool> OwnsItemAsync(Player player, int assetID)
	{
		ServerGuard();
		using HttpResponseMessage res = await _client.GetAsync(Globals.ApiEndpoint.PathJoin($"/v1/store/{assetID}/owner?userID={player.UserID}"));
		res.EnsureSuccessStatusCode();

		APIOwnsItem item = await res.Content.ReadFromJsonAsync(APIGenerationContext.Default.APIOwnsItem);
		return item.Owned;
	}

	private void SendPurchaseRes(bool status)
	{
		RpcId(1, nameof(NetRecvPurchaseRes), _currentPurchaseRef, status, _currentExpectedPrice);
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private async void NetRecvPurchase(int assetID, string refID)
	{
		long generation = ++_purchasePromptGeneration;
		_currentPurchaseRef = refID;
		_currentExpectedPrice = 0;

		PT.Print("Purchase initiated with ID ", assetID);

		try
		{
			APIStoreItem storeItem = await PolyAPI.GetStoreItem(assetID);
			if (IsDeleted || generation != _purchasePromptGeneration || _currentPurchaseRef != refID) return;
			if (!storeItem.Price.HasValue) throw new Exception("This item does not have a price");
			_currentExpectedPrice = storeItem.Price.Value;
			if (_purchasePrompt == null)
			{
				SendPurchaseRes(false);
				return;
			}
			await _purchasePrompt.Prompt(storeItem);
		}
		catch (Exception ex)
		{
			if (IsDeleted || generation != _purchasePromptGeneration || _currentPurchaseRef != refID) return;
			PT.PrintErr("Purchase processing failure: ", ex.Message);
			SendPurchaseRes(false);
		}
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable)]
	private void NetRecvPurchaseRes(string refID, bool accepted, int expectedPrice)
	{
		int peerID = RemoteSenderId;
		Player? plr = Root.Players.GetPlayerFromPeerID(peerID);

		if (plr != null && IsCurrentPurchaseSession(plr))
		{
			if (_pendingPurchases.TryGetValue(refID, out var request))
			{
				if (request.Player != plr)
				{
					// Player mismatch
					return;
				}
				if (accepted)
				{
					_pendingPurchases.Remove(refID, out PurchaseRequest req);
					_processingPurchases.Add(req.TaskSource);
					req.ExpectedPrice = expectedPrice;
					RequestProcessPurchase(req);
				}
				else
				{
					// Purchase declined
					_pendingPurchases.Remove(refID);
					_pendingPlayers.Remove(plr);
					request.TaskSource.TrySetResult(false);
				}
			}
		}
	}

	private async void RequestProcessPurchase(PurchaseRequest req)
	{
		if (!Root.Network.IsProd || Root.IsLocalTest)
		{
			SendProcessSuccessful(req, true);
			return;
		}

		try
		{
			List<KeyValuePair<string, string>> formVariables =
			[
				new("assetID", req.AssetID.ToString()),
				new("userID", req.Player.UserID.ToString()),
				new("expectedPrice", req.ExpectedPrice.ToString()),
				new("timestamp", req.Timestamp.ToString("yyyy-MM-ddTHH:mm:ssZ")),
			];
			FormUrlEncodedContent formContent = new(formVariables);

			_client.DefaultRequestHeaders["Authorization"] = PolyServerAPI.AuthToken;
			using var pa = await _client.PostAsync(
				Globals.ApiEndpoint.PathJoin("/v1/game/server/purchase"),
				formContent
			);

			pa.EnsureSuccessStatusCode();
			APIPurchaseResponse purchaseRes = await pa.Content.ReadFromJsonAsync(ServerAPIGenerationContext.Default.APIPurchaseResponse);
			SendProcessSuccessful(req, purchaseRes.Success);
		}
		catch (Exception ex)
		{
			PT.PrintErr("Purchase processing failure: ", ex.Message);
			SendProcessSuccessful(req, false);
		}
	}

	private void SendProcessSuccessful(PurchaseRequest req, bool status)
	{
		// Release this operation before completing its task. Continuations can
		// immediately open another prompt; an old completion must not erase that
		// new prompt's reservation or send its result after the new prompt RPC.
		_pendingPlayers.Remove(req.Player);
		_processingPurchases.Remove(req.TaskSource);
		try
		{
			if (IsCurrentPurchaseSession(req.Player))
				RpcId(req.Player.PeerID, nameof(NetRecvPurchaseProcessRes), req.ReferenceId, status);
		}
		finally { req.TaskSource.TrySetResult(status); }
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvPurchaseProcessRes(string refID, bool success)
	{
		if (refID != _currentPurchaseRef) return;
		_currentPurchaseRef = "";
		_purchasePromptGeneration++;

		if (success)
		{
			_purchasePrompt?.PlayPurchaseSuccess();
		}
		else
		{
			// TODO: Implement error modal
			_purchasePrompt?.Hide();
		}
	}

	private void CleanupExpiredPurchases()
	{
		if (_pendingPurchases.Count == 0) return;

		List<string> keysToRemove = [];
		DateTime expireTime = DateTime.Now.AddMinutes(-5);

		foreach (var kvp in _pendingPurchases)
		{
			if (kvp.Value.Timestamp < expireTime
				|| kvp.Value.Player.IsDeleted
				|| !ReferenceEquals(Root.Players.GetPlayerFromPeerID(kvp.Value.Player.PeerID), kvp.Value.Player))
			{
				keysToRemove.Add(kvp.Key);
			}
		}

		foreach (var key in keysToRemove)
		{
			var request = _pendingPurchases[key];
			_pendingPurchases.Remove(key);
			_pendingPlayers.Remove(request.Player);

			request.TaskSource.TrySetException(new TimeoutException("Purchase request timed out or its player disconnected."));
		}
	}

	public struct PurchaseRequest
	{
		public string ReferenceId;
		public Player Player;
		public int AssetID;
		public int ExpectedPrice;
		public TaskCompletionSource<bool> TaskSource;
		public DateTime Timestamp;
	}

	private void ServerGuard()
	{
		if (!Root.Network.IsServer) throw new InvalidOperationException("Purchases can only be accessed by server");
	}
}
