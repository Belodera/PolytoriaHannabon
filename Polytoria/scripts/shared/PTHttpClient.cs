// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
#if !USE_NATIVE_HTTP
using System.Net;
#endif

namespace Polytoria.Shared;

public partial class PTHttpClient
{
	private const int DefaultDownloadChunkSize = 65536;
	private const int DefaultRequestTimeoutSeconds = 30;
	public const int LargeResponseTimeoutSeconds = 120;
#if USE_NATIVE_HTTP
	private static readonly HttpClient _httpClient = new(
		new HttpClientHandler
		{
			AllowAutoRedirect = false
		}
	);
#endif
	public ConcurrentDictionary<string, string> DefaultRequestHeaders { get; set; } = new(StringComparer.OrdinalIgnoreCase);

	public PTHttpClient()
	{
		DefaultRequestHeaders["User-Agent"] = $"Polytoria Client {Globals.AppVersion}";
	}

#if !USE_NATIVE_HTTP
	public Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg) => SendAsync(msg, DefaultRequestTimeoutSeconds);

	public Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg, int timeoutSeconds)
	{
		Dictionary<string, string> mergedHeaders = new(StringComparer.OrdinalIgnoreCase);

		foreach ((string k, string v) in DefaultRequestHeaders)
			mergedHeaders[k] = v;

		foreach (var item in msg.Headers)
			mergedHeaders[item.Key] = string.Join(", ", item.Value);

		// Add content headers if present
		if (msg.Content != null)
		{
			foreach (var item in msg.Content.Headers)
				mergedHeaders[item.Key] = string.Join(", ", item.Value);
		}
		List<string> headers = mergedHeaders.Select(header => header.Key + ": " + header.Value).ToList();

		TaskCompletionSource<HttpResponseMessage> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

		// needs to be callable due to add_child
		Callable.From(() =>
		{
			// Workaround since callable dont support async
			async void a()
			{
				HttpRequest? req = null;
				try
				{
					byte[] body = msg.Content != null ? await msg.Content.ReadAsByteArrayAsync() : [];
					req = new HttpRequest
					{
						DownloadChunkSize = DefaultDownloadChunkSize,
						MaxRedirects = 0,
						Timeout = timeoutSeconds
					};
					Globals.Singleton.AddChild(req);

					req.RequestCompleted += (result, responseCode, responseHeaders, responseBody) =>
					{
						try
						{
							if (result != (long)HttpRequest.Result.Success)
							{
#if PT_DOCKER
								if (result == (long)HttpRequest.Result.TlsHandshakeError)
									PT.PrintWarn($"Room HTTPS handshake failed for host {msg.RequestUri?.IdnHost ?? "(unknown)"}.");
#endif
								throw new HttpRequestException($"HttpRequest failed with result: {result}");
							}
							HttpResponseMessage response = new((HttpStatusCode)responseCode)
							{
								Content = new ByteArrayContent(responseBody)
							};
							foreach (string header in responseHeaders)
							{
								string[] parts = header.Split(':', 2);
								if (parts.Length != 2) continue;
								string name = parts[0].Trim();
								string value = parts[1].Trim();
								if (!response.Headers.TryAddWithoutValidation(name, value))
									response.Content.Headers.TryAddWithoutValidation(name, value);
							}
							req.QueueFree();
							tcs.TrySetResult(response);
						}
						catch (Exception exception)
						{
							req.QueueFree();
							tcs.TrySetException(exception);
						}
					};

					Error error = req.RequestRaw(
						msg.RequestUri?.ToString() ?? throw new InvalidOperationException("URL is null"),
						[.. headers],
						Enum.Parse<Godot.HttpClient.Method>(msg.Method.Method.ToLower().Capitalize()),
						new ReadOnlySpan<byte>(body)
					);
					if (error != Error.Ok)
						throw new HttpRequestException($"HttpRequest failed with error: {error}");
				}
				catch (Exception exception)
				{
					if (req != null && GodotObject.IsInstanceValid(req)) req.QueueFree();
					tcs.TrySetException(exception);
				}
			}

			a();
		}).CallDeferred();

		return tcs.Task;
	}
#else
	public Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg) => SendAsync(msg, DefaultRequestTimeoutSeconds);

	public Task<HttpResponseMessage> SendAsync(HttpRequestMessage msg, int timeoutSeconds)
	{
		if (Globals.UseNoHttp) throw new HttpRequestException("Http is disabled via feature flag");

		foreach ((string key, string val) in DefaultRequestHeaders)
		{
			if (!msg.Headers.Contains(key)) msg.Headers.TryAddWithoutValidation(key, val);
		}
		if (timeoutSeconds <= 0) return _httpClient.SendAsync(msg);
		return SendWithTimeoutAsync(msg, timeoutSeconds);
	}

	private static async Task<HttpResponseMessage> SendWithTimeoutAsync(HttpRequestMessage msg, int timeoutSeconds)
	{
		using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(timeoutSeconds));
		return await _httpClient.SendAsync(msg, timeout.Token);
	}
#endif

	public Task<HttpResponseMessage> GetAsync(string url) => GetAsync(url, DefaultRequestTimeoutSeconds);

	public async Task<HttpResponseMessage> GetAsync(string url, int timeoutSeconds)
	{
		using HttpRequestMessage msg = new(HttpMethod.Get, url);
		return await SendAsync(msg, timeoutSeconds);
	}

	public async Task<T?> GetFromJsonAsync<T>(string url, JsonTypeInfo<T> jsonTypeInfo)
	{
		using HttpRequestMessage msg = new(HttpMethod.Get, url);
		msg.Headers.TryAddWithoutValidation("Accept", "application/json");

		using HttpResponseMessage response = await SendAsync(msg);
		response.EnsureSuccessStatusCode();

		string json = await response.Content.ReadAsStringAsync();
		return JsonSerializer.Deserialize(json, jsonTypeInfo);
	}

	public async Task<byte[]> GetByteArrayAsync(string url)
	{
		using HttpRequestMessage msg = new(HttpMethod.Get, url);
		using HttpResponseMessage response = await SendAsync(msg, LargeResponseTimeoutSeconds);
		response.EnsureSuccessStatusCode();

		return await response.Content.ReadAsByteArrayAsync();
	}

	public async Task<HttpResponseMessage> PostAsync(string url, HttpContent content)
	{
		using HttpRequestMessage msg = new(HttpMethod.Post, url)
		{
			Content = content
		};

		return await SendAsync(msg);
	}

	public async Task<HttpResponseMessage> PostAsJsonAsync<T>(string url, T value, JsonTypeInfo<T> jsonTypeInfo)
	{
		string json = JsonSerializer.Serialize(value, jsonTypeInfo);

		using HttpRequestMessage msg = new(HttpMethod.Post, url)
		{
			Content = new StringContent(json, Encoding.UTF8, "application/json")
		};

		return await SendAsync(msg);
	}

	public async Task<string> GetStringAsync(string url)
	{
		using HttpResponseMessage response = await GetAsync(url);
		response.EnsureSuccessStatusCode();

		return await response.Content.ReadAsStringAsync();
	}
}
