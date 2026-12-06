// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Schemas.API;
using Polytoria.Shared;
using Polytoria.Utils;
using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Polytoria.Mobile.Utils;

public static class PolyMobileAuthAPI
{
	private static readonly PTHttpClient _client = new();
	private static string _authState = "";
	private static long _authGeneration;

	public static event Action<APIMeResponse>? UserAuthenticated;
	public static event Action? AskForAuthentication;

	public static APIMeResponse CurrentUserInfo { get; private set; }

	private static MobileAuthData _authData;
	private const string AuthDataPath = "user://auth2";

	public static async void SetupClient()
	{
		long generation = Interlocked.Increment(ref _authGeneration);
		MobileAuthData authData = new();

		try
		{
			if (FileAccess.FileExists(AuthDataPath))
			{
				using FileAccess access = FileAccess.Open(AuthDataPath, FileAccess.ModeFlags.Read);
				string data = access.GetAsText();
				MobileAuthData? auth = JsonSerializer.Deserialize(data, MobileAuthDataGenerationContext.Default.MobileAuthData);
				if (auth != null)
				{
					PT.Print("Existing auth data exists, using");
					authData = auth.Value;
				}
			}
		}
		catch (Exception ex)
		{
			PT.PrintWarn("Saved mobile authentication data could not be read: ", ex.Message);
		}

		if (generation != Volatile.Read(ref _authGeneration)) return;
		_authData = authData;

		if (authData.Token == null)
		{
			AskForAuthentication?.Invoke();
		}
		else
		{
			await LoginWithAuthToken(authData.Token, generation);
		}
	}

	private static void SaveAuthData()
	{
		FileAccess authData = FileAccess.Open(AuthDataPath, FileAccess.ModeFlags.Write);
		authData.StoreString(JsonSerializer.Serialize(_authData, MobileAuthDataGenerationContext.Default.MobileAuthData));
		authData.Close();
	}

	public static void StartMobileAuth()
	{
		Interlocked.Increment(ref _authGeneration);
		_authState = Guid.NewGuid().ToString();
		OS.ShellOpen(Globals.MainEndpoint.PathJoin("/auth/mobile?state=" + _authState));
	}

	public static async Task LoginWithCodeAndState(string code, string state)
	{
		long generation = Interlocked.Increment(ref _authGeneration);
		using HttpResponseMessage response = await _client.PostAsJsonAsync(Globals.ApiEndpoint.PathJoin("/v1/mobile/token"), new APIMobileTokenRequest()
		{
			Code = code,
			State = state
		}, APIGenerationContext.Default.APIMobileTokenRequest);
		if (generation != Volatile.Read(ref _authGeneration)) return;
		if (response.IsSuccessStatusCode)
		{
			APIMobileTokenResponse tokenRes = await response.Content.ReadFromJsonAsync(APIGenerationContext.Default.APIMobileTokenResponse);
			if (generation != Volatile.Read(ref _authGeneration)) return;
			if (tokenRes.Success && !string.IsNullOrEmpty(tokenRes.Token))
			{
				await LoginWithAuthToken(tokenRes.Token, generation);
			}
			else
				throw new AuthenticationException("The mobile sign-in response did not include a valid token");
		}
		else
		{
			PT.PrintErr(response);
			throw new AuthenticationException("Something went wrong");
		}
	}

	public static async Task LoginWithAuthToken(string userToken)
	{
		long generation = Interlocked.Increment(ref _authGeneration);
		await LoginWithAuthToken(userToken, generation);
	}

	private static async Task LoginWithAuthToken(string userToken, long generation)
	{
		PolyAPI.SetAuthToken(userToken);
		try
		{
			APIMeResponse me = await PolyAPI.GetCurrentUser();
			if (generation != Volatile.Read(ref _authGeneration)) return;

			_authData.Username = me.Username;
			_authData.Token = userToken;
			_authData.UserID = me.Id;
			SaveAuthData();
			PT.Print("Hello!! ", me.Username);

			CurrentUserInfo = me;
			UserAuthenticated?.Invoke(me);
		}
		catch (Exception ex)
		{
			if (generation != Volatile.Read(ref _authGeneration)) return;
			if (OS.IsDebugBuild())
			{
				OS.Alert($"{ex}", "Authentication Failure");
			}
			else
			{
				OS.Alert("Your session has expired, please log back in again.", "Authentication Failure");
			}
			AskForAuthentication?.Invoke();
		}
	}
}


[JsonSerializable(typeof(MobileAuthData))]
internal partial class MobileAuthDataGenerationContext : JsonSerializerContext { }

public struct MobileAuthData
{
	[JsonInclude]
	public string Token { get; set; }

	[JsonInclude]
	public int UserID { get; set; }

	[JsonInclude]
	public string Username { get; set; }
}
