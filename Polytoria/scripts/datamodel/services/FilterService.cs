// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Polytoria.Datamodel.Services;

[Static("Filter"), ExplorerExclude]
[SaveIgnore]
public sealed partial class FilterService : Instance
{
	private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(50);
	private static readonly System.Net.Http.HttpClient BrowserChatFilterClient = new() { Timeout = TimeSpan.FromSeconds(4) };
	internal static bool RequiresHostedChatFilter =>
		!string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("HANNABON_SERVER_BUNDLE_RELEASE"))
		|| !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("HANNABON_CHAT_FILTER_TOKEN"));
	internal static async Task<string> FilterHannabonBrowserChat(string input)
	{
		string token = System.Environment.GetEnvironmentVariable("HANNABON_CHAT_FILTER_TOKEN") ?? "";
		if (token.Length == 0) throw new InvalidOperationException("Hosted chat filter is unavailable.");
		int port = int.TryParse(System.Environment.GetEnvironmentVariable("HANNABON_HTTP_PORT"), out int configured) ? configured
			: int.TryParse(System.Environment.GetEnvironmentVariable("PORT"), out configured) ? configured : 8080;
		using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/internal/chat-filter");
		request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
		request.Content = new StringContent(JsonSerializer.Serialize(new { message = input }), Encoding.UTF8, "application/json");
		using var response = await BrowserChatFilterClient.SendAsync(request);
		response.EnsureSuccessStatusCode();
		using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
		return result.RootElement.GetProperty("message").GetString() ?? throw new InvalidOperationException("Invalid filter reply.");
	}
	private static List<string> _profanityList = [];
	private static bool _profanityLoadAttempted;

	private static bool UsesBundledFilter() => OS.HasFeature("offline")
		|| !string.IsNullOrWhiteSpace(System.Environment.GetEnvironmentVariable("HANNABON_SERVER_BUNDLE_RELEASE"));

	private static bool IsRegexEntry(string entry)
	{
		return Regex.IsMatch(entry, @"[\\(\[\^$|+?{]");
	}

	internal static bool Matches(string input, string pattern)
	{
		try
		{
			return Regex.IsMatch(input, pattern, RegexOptions.IgnoreCase, RegexMatchTimeout);
		}
		catch (RegexMatchTimeoutException)
		{
			// Fail closed when a configured expression exceeds its time budget.
			return true;
		}
		catch (ArgumentException)
		{
			return false;
		}
	}

	public override void Init()
	{
		base.Init();
		LoadFilter();
	}

	private static async void LoadFilter()
	{
		if (_profanityLoadAttempted) return;
		_profanityLoadAttempted = true;
		try
		{
			if (UsesBundledFilter())
			{
				// Hosted rooms are deliberately deny-by-default at the network
				// boundary. Use Polytoria's built-in offline fallback here rather
				// than starting a live API request that can never succeed (and
				// retriggering it on every chat message).
				_profanityList = ["swear"];
				return;
			}
			string rawdata = await PolyAPI.GetProfanityList();
			_profanityList = [.. rawdata.Split(["\n"], StringSplitOptions.RemoveEmptyEntries)];
		}
		catch (Exception err)
		{
			PT.PrintErr("Failed to get profanity list: ", err);
		}
	}

	[ScriptMethod]
	public static string Filter(string input)
	{
		if (_profanityList.Count == 0)
		{
			LoadFilter();
			return new string('*', input.Length);
		}

		string matchInput = Regex.Replace(input, @"[\u200B\uFEFF]", "");
		matchInput = Regex.Replace(matchInput, @"\s+", " ").Trim();

		foreach (string filter in _profanityList)
		{
			string f = filter.Trim();
			if (!f.Contains(' ') && !f.Contains(@"\s")) continue;
			if (IsRegexEntry(f))
			{
				if (Matches(matchInput, f))
					return new string('*', input.Length);
			}
			else if (f.Contains('*'))
			{
				string regex = Regex.Replace(f, @"(?<!\.)\*", ".*").Replace(" ", @"\s+");
				if (Matches(matchInput, regex))
					return new string('*', input.Length);
			}
			else
			{
				string regex = @"\b" + Regex.Escape(f).Replace(@"\ ", @"\s+") + @"\b";
				if (Matches(matchInput, regex))
					return new string('*', input.Length);
			}
		}

		string[] words = input.Split([" "], StringSplitOptions.RemoveEmptyEntries);
		List<string> filteredWords = [];
		foreach (string word in words)
		{
			string matchWord = Regex.Replace(word.Trim(), @"[\u200B\uFEFF]", "");
			bool found = false;
			foreach (string filter in _profanityList)
			{
				string f = filter.Trim();
				if (IsRegexEntry(f))
				{
					if (Matches(matchWord, "^" + f))
					{
						filteredWords.Add(new string('*', word.Length));
						found = true;
						break;
					}
				}
				else if (f.Contains('*'))
				{
					string regex = "^" + Regex.Replace(f, @"(?<!\.)\*", ".*");
					if (Matches(matchWord, regex))
					{
						filteredWords.Add(new string('*', word.Length));
						found = true;
						break;
					}
				}
				else
				{
					if (matchWord.Equals(f, StringComparison.OrdinalIgnoreCase))
					{
						filteredWords.Add(new string('*', word.Length));
						found = true;
						break;
					}
				}
			}

			if (!found)
			{
				filteredWords.Add(word);
			}
		}

		return string.Join(" ", filteredWords.ToArray());
	}
}
