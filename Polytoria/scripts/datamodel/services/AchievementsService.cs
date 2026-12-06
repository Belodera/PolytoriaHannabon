// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Client.WebAPI;
using Polytoria.Networking;
using Polytoria.Schemas.API;
using Polytoria.Scripting;
using Polytoria.Shared;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;

namespace Polytoria.Datamodel.Services;

[Static("Achievements")]
public sealed partial class AchievementsService : Instance
{
	private const int MaxRequestsPerMinute = 30;
	private const int RequestsPerPlayerModifier = 10;

	private readonly PTHttpClient _client = new();

	private bool _useAchievementSound = true;
	private bool _notifyAchievements = true;
	private readonly HashSet<int> _gotAchievements = [];
	private int _requestsThisMinute = 0;
	private long _currentMinute = -1;
	private readonly Dictionary<int, int> _robloxPoints = [];
	private readonly PTSignal _robloxPointsAwarded = new();

	[ScriptLegacyProperty("PointsAwarded")]
	public PTSignal RobloxPointsAwarded => _robloxPointsAwarded;

	[ScriptLegacyMethod("AwardBadge")]
	public async Task<bool> RobloxAwardBadge(int userID, int badgeID)
	{
		ServerGuard();
		if (userID <= 0 || badgeID <= 0) throw new ArgumentOutOfRangeException(nameof(badgeID));
		// Creator badge IDs identify achievements within the hosted game. They
		// must never be sent to Polytoria's unrelated global achievement API.
		await Root.Datastore.RobloxGetDataStore("RobloxBadges").SetAsync($"{userID}:{badgeID}", true);
		return true;
	}

	[ScriptLegacyMethod("UserHasBadge")]
	public Task<bool> RobloxUserHasBadge(int userID, int badgeID) => RobloxUserHasBadgeAsync(userID, badgeID);

	[ScriptLegacyMethod("UserHasBadgeAsync")]
	public async Task<bool> RobloxUserHasBadgeAsync(int userID, int badgeID)
	{
		ServerGuard();
		if (userID <= 0 || badgeID <= 0) throw new ArgumentOutOfRangeException(nameof(badgeID));
		return await Root.Datastore.RobloxGetDataStore("RobloxBadges").GetAsync($"{userID}:{badgeID}") is true;
	}

	[ScriptLegacyMethod("GetAwardablePoints")]
	public int RobloxGetAwardablePoints(int userID = 0) => int.MaxValue - _robloxPoints.GetValueOrDefault(userID);

	[ScriptLegacyMethod("AwardPoints")]
	public int RobloxAwardPoints(int userID, int points)
	{
		int awarded = Math.Max(0, points);
		int balance = checked(_robloxPoints.GetValueOrDefault(userID) + awarded);
		_robloxPoints[userID] = balance;
		_robloxPointsAwarded.Invoke(userID, awarded, balance, balance);
		return awarded;
	}

	[ScriptProperty] public PTSignal<int> GotAchievement { get; private set; } = new();

	[Editable, ScriptProperty]
	public bool UseAchievementSound
	{
		get => _useAchievementSound;
		set
		{
			_useAchievementSound = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool NotifyAchievements
	{
		get => _notifyAchievements;
		set
		{
			_notifyAchievements = value;
			OnPropertyChanged();
		}
	}

	private bool UseRequest()
	{
		long minute = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;
		if (_currentMinute != minute)
		{
			_currentMinute = minute;
			_requestsThisMinute = 0;
		}

		if (_requestsThisMinute >= MaxRequestsPerMinute + (RequestsPerPlayerModifier * Root.Players.PlayersCount))
		{
			return false;
		}
		else
		{
			_requestsThisMinute++;
			return true;
		}
	}

	[ScriptMethod, ScriptLegacyMethod("Award")]
	public async void Award(int userID, int achievementID, PTCallback? callback)
	{
		try
		{
			await AwardAsync(userID, achievementID);
		}
		catch (Exception exception)
		{
			callback?.Invoke(false, exception.Message);
			return;
		}
		callback?.Invoke(true);
	}

	[ScriptMethod]
	public async Task AwardAsync(int userID, int achievementID)
	{
		ServerGuard();

		Player? targetPlr = Root.Players.GetPlayerByID(userID);
		int targetPeerID = targetPlr?.PeerID ?? -1;


		if (!UseRequest())
		{
			throw new Exception("Request limit exceeded, please try again later.");
		}

		bool hasPrev = false;

		if (Root.Network.IsProd)
		{
			hasPrev = await RequestHasAchievement(userID, achievementID);
			await RequestGiveAchievement(userID, achievementID);
		}

		if (IsDeleted) return;
		if (targetPlr != null && !targetPlr.IsDeleted
			&& ReferenceEquals(Root.Players.GetPlayerFromPeerID(targetPeerID), targetPlr)
			&& Root.Network.IsCurrentPlayerSession(targetPlr)
			&& (!hasPrev || Root.IsLocalTest))
		{
			RpcId(targetPeerID, nameof(NetRecvAchievement), achievementID);
		}
	}

	[NetRpc(AuthorityMode.Authority, TransferMode = TransferMode.Reliable)]
	private void NetRecvAchievement(int id)
	{
		if (_gotAchievements.Contains(id)) return;
		_gotAchievements.Add(id);
		GotAchievement.Invoke(id);
	}

	[ScriptMethod, ScriptLegacyMethod("HasAchievement")]
	public async void HasAchievement(int userID, int achievementID, PTCallback callback)
	{
		bool hasAchievement;
		try
		{
			hasAchievement = await HasAchievementAsync(userID, achievementID);
		}
		catch (Exception exception)
		{
			callback.Invoke(false, false, exception.Message);
			return;
		}
		callback.Invoke(hasAchievement, true);
	}

	[ScriptMethod]
	public async Task<bool> HasAchievementAsync(int userID, int achievementID)
	{
		ServerGuard();

		if (!UseRequest())
		{
			throw new Exception("Request limit exceeded, please try again later.");
		}

		if (Root.Network.IsProd)
		{
			return await RequestHasAchievement(userID, achievementID);
		}

		return false;
	}

	internal async Task RequestGiveAchievement(int userID, int achievementID)
	{
		SetHttpClientAuthToken();

		List<KeyValuePair<string, string>> formVariables =
		[
			new("userID", userID.ToString()),
			new("achievementID", achievementID.ToString()),
		];
		FormUrlEncodedContent formContent = new(formVariables);

		using var pa = await _client.PostAsync(
			Globals.ApiEndpoint.PathJoin("/v1/game/server/achievements/award"),
			formContent
		);
		pa.EnsureSuccessStatusCode();
	}

	internal async Task<bool> RequestHasAchievement(int userID, int achievementID)
	{
		SetHttpClientAuthToken();
		APIHasAchievementResponse res = await _client.GetFromJsonAsync(
			Globals.ApiEndpoint.PathJoin("/v1/game/server/achievements/has-achievement?userID=" + userID + "&achievementID=" + achievementID),
			ServerAPIGenerationContext.Default.APIHasAchievementResponse
		);
		return res.HasAchievement;
	}

	private void SetHttpClientAuthToken()
	{
		_client.DefaultRequestHeaders["Authorization"] = PolyServerAPI.AuthToken;
	}

	private void ServerGuard()
	{
		if (!Root.Network.IsServer) throw new InvalidOperationException("Achievements can only be accessed by server");
	}
}
