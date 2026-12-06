// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Client.WebAPI;
using Polytoria.Networking;
using Polytoria.Networking.RateLimiters;
using Polytoria.Scripting;
using Polytoria.Shared;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Polytoria.Compatibility.Roblox;

namespace Polytoria.Datamodel.Services;

[Static("Chat"), ExplorerExclude, SaveIgnore]
public sealed partial class ChatService : Instance
{
	private const int AllowedMessagePerWindow = 5;
	private const int AllowedMessageSecondsWindow = 5;
	private const int MaxMsgContentLength = 200;

	private bool _bubbleChatEnabled = true;

	[Editable, ScriptLegacyProperty("BubbleChatEnabled"), SyncVar(ServerOnly = true)]
	public bool BubbleChatEnabled
	{
		get => _bubbleChatEnabled;
		set
		{
			if (_bubbleChatEnabled == value) return;
			_bubbleChatEnabled = value;
			OnPropertyChanged();
		}
	}

	/// <summary>
	/// Fire when there's new chat message from player
	/// </summary>
	[ScriptProperty]
	public PTSignal<Player, string> NewChatMessage { get; private set; } = new();

	/// <summary>
	/// Fire when there's new message from broadcast/unicast
	/// </summary>
	[ScriptProperty]
	public PTSignal<string> MessageReceived { get; private set; } = new();

	/// <summary>
	/// Fire when the sent message is declined by the server
	/// </summary>
	[ScriptProperty]
	public PTSignal MessageDeclined { get; private set; } = new();

	/// <summary>
	/// Predicate function to determine if this message should be sent or not
	/// </summary>
	[ScriptProperty]
	public PTFunction? ChatPredicate { get; set; }

	private readonly PTHttpClient _client = new();

	private static readonly Dictionary<string, string> _builtInEmojis = [];
	public static IReadOnlyDictionary<string, string> BuiltInEmojis => _builtInEmojis;
	private const string EmojisPath = "res://assets/textures/client/emojis/";

	private readonly Dictionary<Player, SlidingWindowRateLimiter> _playerToRateLimiter = [];

	static ChatService()
	{
		if (!Globals.GDAvailable) return;
		foreach (string emojiFile in ResourceLoader.ListDirectory(EmojisPath))
		{
			string path = EmojisPath.PathJoin(emojiFile);
			if (ResourceLoader.Exists(path))
			{
				_builtInEmojis.Add(emojiFile[..^4], path);
			}
		}
	}

	public override void Ready()
	{
		Root.Players.PlayerRemoved.Connect(OnPlayerRemoved);
		base.Ready();
	}

	private void OnPlayerRemoved(Player plr)
	{
		_playerToRateLimiter.Remove(plr);
	}

	public void SendChatMessage(string msgContent)
	{
		if (msgContent.Length > MaxMsgContentLength)
		{
			// Exceeded the maximum message content length
			NetMessageDeclined();
			BroadcastMessage($"[!] Your chat message is too long");
			return;
		}

		RpcId(1, nameof(NetServerRecvChatMessage), msgContent);
	}

	[NetRpc(AuthorityMode.Any, TransferMode = TransferMode.Reliable, TransferChannel = 2)]
	private async void NetServerRecvChatMessage(string msgContent)
	{
		int peerID = RemoteSenderId;
		Player? player = Root.Players.GetPlayerFromPeerID(peerID);
		if (!IsCurrentChatPlayerSession(player, peerID)) return;
		// Clients normally enforce this in SendChatMessage, but the RPC is an
		// untrusted boundary. Reject oversized payloads before the remote filter
		// processes them.
		if (string.IsNullOrWhiteSpace(msgContent) || msgContent.Length > MaxMsgContentLength)
		{
			if (player != null) RpcId(peerID, nameof(NetMessageDeclined));
			return;
		}

		// Check CanChat / Age restricted limitations
		if (player != null && (!player.CanChat || player.IsAgeRestricted))
		{
			RpcId(peerID, nameof(NetMessageDeclined));
			return;
		}

		// Charge before the hosted filter yields, just as browser chat does.
		if (!_playerToRateLimiter.TryGetValue(player!, out var rateLimit))
		{
			_playerToRateLimiter[player!] = new(AllowedMessagePerWindow, TimeSpan.FromSeconds(AllowedMessageSecondsWindow));
			rateLimit = _playerToRateLimiter[player!];
		}
		if (!rateLimit.TryAccept())
		{
			RpcId(peerID, nameof(NetMessageDeclined));
			UnicastMessage($"[!] You need to cool off! Wait {AllowedMessageSecondsWindow} seconds before sending another message", player!);
			return;
		}

		string filteredContent;
		try
		{
			filteredContent = FilterService.RequiresHostedChatFilter
				? await FilterService.FilterHannabonBrowserChat(msgContent)
				: FilterService.Filter(msgContent);
		}
		catch
		{
			if (!IsCurrentChatPlayerSession(player, peerID)) return;
			RpcId(peerID, nameof(NetMessageDeclined));
			UnicastMessage("[!] Chat filtering is temporarily unavailable. Please try again.", player!);
			return;
		}
		if (!IsCurrentChatPlayerSession(player, peerID)) return;
		if (!player!.CanChat || player.IsAgeRestricted)
		{
			RpcId(peerID, nameof(NetMessageDeclined));
			return;
		}

		if (player != null)
		{
			if (!player.IsAdmin)
			{
				// Escape BBCode
				filteredContent = filteredContent.Replace("[", "[lb]");
			}

			if (filteredContent.Length > MaxMsgContentLength)
			{
				// Exceeded the maximum message content length
				RpcId(peerID, nameof(NetMessageDeclined));
				UnicastMessage($"[!] Your chat message is too long", player);
				return;
			}

			if (ChatPredicate != null)
			{
				// Handle ChatPredicate
				object?[] res;
				try { res = await ChatPredicate.Call(player, filteredContent); }
				catch (Exception exception)
				{
					PT.PrintErr("Chat predicate failed: ", exception.Message);
					if (!IsCurrentChatPlayerSession(player, peerID)) return;
					RpcId(peerID, nameof(NetMessageDeclined));
					return;
				}
				// The filter may yield while its sender disconnects; do not continue
				// into rate-limit, RPC, or chat-broadcast work for a stale player.
				if (!IsCurrentChatPlayerSession(player, peerID)) return;
				if (res.Length > 0 && res[0] is bool b && !b)
				{
					RpcId(peerID, nameof(NetMessageDeclined));
					return;
				}
			}

			// Log chat message
			_ = LogChatMessageAsync(player.UserID, filteredContent);

			PT.Print(player.Name, ": ", filteredContent);
			Rpc(nameof(NetRecvChatMessage), player.UserID, filteredContent);
		}
	}

	private bool IsCurrentChatPlayerSession(Player? player, int peerID) =>
		player is { IsDeleted: false } && player.PeerID == peerID
			&& Root.Network.IsCurrentPlayerSession(player);

	internal async Task ReceiveHannabonBrowserChat(Player player, string msgContent)
	{
		int peerID = player.PeerID;
		if (!IsCurrentChatPlayerSession(player, peerID)) return;
		if (!player.CanChat || player.IsAgeRestricted)
		{
			Root.Network.SendHannabonBrowserChatDeclined(peerID, "Chat is unavailable for this account.");
			return;
		}
		if (string.IsNullOrWhiteSpace(msgContent) || msgContent.Length > MaxMsgContentLength)
		{
			Root.Network.SendHannabonBrowserChatDeclined(peerID,
				$"Your chat message is too long (maximum {MaxMsgContentLength} characters).");
			return;
		}
		// Charge the per-player budget before the hosted filter await. Otherwise
		// concurrent browser packets can fan out unbounded filter requests before
		// any of them reach the rate limiter.
		if (!_playerToRateLimiter.TryGetValue(player, out var rateLimit))
		{
			_playerToRateLimiter[player] = new(AllowedMessagePerWindow, TimeSpan.FromSeconds(AllowedMessageSecondsWindow));
			rateLimit = _playerToRateLimiter[player];
		}
		if (!rateLimit.TryAccept())
		{
			Root.Network.SendHannabonBrowserChatDeclined(peerID,
				$"You need to cool off! Wait {AllowedMessageSecondsWindow} seconds before sending another message.");
			return;
		}

		string filteredContent;
		try { filteredContent = await FilterService.FilterHannabonBrowserChat(msgContent); }
		catch (Exception exception)
		{
			PT.PrintErr("Hosted chat filtering failed: ", exception.Message);
			if (IsCurrentChatPlayerSession(player, peerID))
				Root.Network.SendHannabonBrowserChatDeclined(peerID, "Chat filtering is temporarily unavailable. Please try again.");
			return;
		}
		if (!IsCurrentChatPlayerSession(player, peerID)) return;
		if (!player.CanChat || player.IsAgeRestricted)
		{
			Root.Network.SendHannabonBrowserChatDeclined(peerID, "Chat is unavailable for this account.");
			return;
		}
		if (!player.IsAdmin) filteredContent = filteredContent.Replace("[", "[lb]");
		if (filteredContent.Length > MaxMsgContentLength)
		{
			Root.Network.SendHannabonBrowserChatDeclined(peerID,
				$"Your chat message is too long (maximum {MaxMsgContentLength} characters).");
			return;
		}
		if (ChatPredicate != null)
		{
			object?[] result;
			try { result = await ChatPredicate.Call(player, filteredContent); }
			catch (Exception exception)
			{
				PT.PrintErr("Browser chat predicate failed: ", exception.Message);
				// The predicate may fail after yielding, just like it may accept or
				// reject after yielding. Never send its stale reply to a recycled peer ID.
				if (!IsCurrentChatPlayerSession(player, peerID)) return;
				Root.Network.SendHannabonBrowserChatDeclined(peerID, "That chat message could not be sent.");
				return;
			}
			if (!IsCurrentChatPlayerSession(player, peerID)) return;
			if (result.Length > 0 && result[0] is bool accepted && !accepted)
			{
				Root.Network.SendHannabonBrowserChatDeclined(peerID, "That chat message could not be sent.");
				return;
			}
		}
		if (!IsCurrentChatPlayerSession(player, peerID)) return;

		_ = LogChatMessageAsync(player.UserID, filteredContent);
		PT.Print(player.Name, ": ", filteredContent);
		Rpc(nameof(NetRecvChatMessage), player.UserID, filteredContent);
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable, CallLocal = true, TransferChannel = 2)]
	private void NetRecvChatMessage(int userID, string msgContent)
	{
		Player? player = Root.Players.GetPlayerByID(userID);

		if (player != null)
		{
			int peerID = player.PeerID;
			if (Root.Network.IsServer && !IsCurrentChatPlayerSession(player, peerID)) return;
			string formatted = FormatEmojis(msgContent);
			NewChatMessage.Invoke(player, formatted);
			if (Root.Network.IsServer && !IsCurrentChatPlayerSession(player, peerID)) return;
			player.InvokeChatted(formatted);
			if (Root.Network.IsServer && !IsCurrentChatPlayerSession(player, peerID)) return;
			// Native clients render bubbles from Player.Chatted. Browser peers use a
			// separate presentation bridge, so mirror accepted player chat there too.
			// Send the filtered source text: the browser's Label3D does not parse the
			// native RichTextLabel emoji markup produced by FormatEmojis.
			Root.Network.BroadcastHannabonBrowserBubbleChat(player, msgContent, 0, playerChat: true);
		}
		else
		{
			PT.PrintWarn(userID, " not found in chat");
		}
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable, TransferChannel = 2)]
	private void NetMessageDeclined()
	{
		MessageDeclined.Invoke();
	}

	[NetRpc(AuthorityMode.Server, TransferMode = TransferMode.Reliable, TransferChannel = 2)]
	private void NetRecvBroadcastMessage(string msgContent)
	{
		MessageReceived.Invoke(FormatEmojis(msgContent));
	}

	[ScriptMethod]
	public void BroadcastMessage(string msg)
	{
		string formatted = FormatEmojis(msg);
		MessageReceived.Invoke(formatted);
		if (HasAuthority)
			Rpc(nameof(NetRecvBroadcastMessage), formatted);
	}

	[ScriptMethod]
	public void UnicastMessage(string msg, Player plr)
	{
		// A retained Player can outlive its socket while persistence cleanup is
		// yielding. Never resolve that stale peer ID against a replacement socket.
		if (Root.Network.IsServer && !IsCurrentChatPlayerSession(plr, plr.PeerID)) return;
		string formatted = FormatEmojis(msg);
		if (plr == Root.Players.LocalPlayer)
		{
			MessageReceived.Invoke(formatted);
		}
		else
		{
			RpcId(plr.PeerID, nameof(NetRecvBroadcastMessage), formatted);
		}
	}

	/// <summary>
	/// Roblox legacy bubble chat. This is deliberately distinct from Polytoria's
	/// player chat feed: server scripts commonly use it for NPC speech and world
	/// prompts, and the first argument is the world instance the bubble follows.
	/// </summary>
	[ScriptLegacyMethod("Chat")]
	public void RobloxChat(Instance target, string message, object? color = null)
	{
		if (target == null || target.IsDeleted || string.IsNullOrWhiteSpace(message)) return;
		string bounded = message.Length <= MaxMsgContentLength ? message : message[..MaxMsgContentLength];
		int colorValue = color switch
		{
			RobloxEnumItem item => item.Value,
			int value => value,
			long value => checked((int)value),
			double value when double.IsFinite(value) => (int)value,
			_ => 0
		};
		Root.Network.BroadcastHannabonBrowserBubbleChat(target, bounded, colorValue);
	}

	[ScriptLegacyMethod("BroadcastMessage")]
	public void LegacyBroadcastMessage(string msg, object? _ = null)
	{
		BroadcastMessage(msg);
	}

	[ScriptLegacyMethod("UnicastMessage")]
	public void LegacyUnicastMessage(string msg, Player plr)
	{
		UnicastMessage(msg, plr);
	}

	private static readonly Regex _emojiRegex = new(@":([^:\s]+):", RegexOptions.Compiled);

	public static string FormatEmojis(string msg, float scale = 1f)
	{
		int size = Mathf.RoundToInt(24 * scale);
		return _emojiRegex.Replace(msg, match =>
		{
			string name = match.Groups[1].Value;
			if (_builtInEmojis.TryGetValue(name, out string? path))
				return $"[img={size}x{size}]{path}[/img]";
			return match.Value;
		});
	}

	// Logging for moderation
	private async Task LogChatMessageAsync(int userId, string message)
	{
		if (Root.IsLocalTest) return;

		Dictionary<string, string> form = new()
		{
			{ "userID", userId.ToString() },
			{ "message", message }
		};

		FormUrlEncodedContent content = new(form);

		_client.DefaultRequestHeaders["Authorization"] = PolyServerAPI.AuthToken;

		try
		{
			using HttpResponseMessage response = await _client.PostAsync(
				Globals.ApiEndpoint.PathJoin("/v1/game/server/log"), content);
			response.EnsureSuccessStatusCode();
		}
		catch (Exception ex)
		{
			PT.PrintErr($"Chat Logging Error: {ex.Message}");
		}
	}
}
