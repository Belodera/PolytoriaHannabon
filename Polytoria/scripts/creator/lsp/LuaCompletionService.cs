// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Creator.LSP.Schemas;
using Polytoria.Shared;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Polytoria.Creator.LSP;

public class LuaCompletionService(CreatorSession session)
{
	private const int InitializationTimeoutSeconds = 15;
	private readonly string _workspacePath = session.ProjectFolderPath;
	private readonly object _lifecycleLock = new();
	private readonly object _versionLock = new();
	private Process? _luaLSProcess;
	private LspClient? _client;
	private bool _shutdown;
	private readonly Dictionary<string, int> _versions = [];

	public event Action<string, List<LspDiagnostic>>? PublishDiagnostics;

	public static readonly string[] LuaKeywords =
	[
		"and", "break", "do", "else", "elseif", "end",
		"false", "for", "function", "if",
		"in", "local", "nil", "not", "or", "repeat",
		"return", "then", "true", "until", "while",
		"continue", "const"
	];

	public async Task InitAsync()
	{
		Process? process = null;
		LspClient? client = null;
		bool processRegistered = false;
		bool clientRegistered = false;
		try
		{
			ProcessStartInfo processStartInfo = new()
			{
				FileName = NativeBinHelper.ResolveLuauLspBinPath(),
				Arguments = "lsp --stdio --definitions=@poly=.poly/luau/def.d.luau",
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				UseShellExecute = false,
				CreateNoWindow = true,
				WorkingDirectory = _workspacePath
			};

			process = Process.Start(processStartInfo) ?? throw new Exception("Failed to start language server process");
			lock (_lifecycleLock)
			{
				if (_shutdown) throw new OperationCanceledException("Language server session is already closed.");
				_luaLSProcess = process;
				processRegistered = true;
			}

			process.ErrorDataReceived += (sender, e) =>
			{
				if (!string.IsNullOrEmpty(e.Data))
					PT.PrintErr($"Luau LSP: {e.Data}");
			};

			process.BeginErrorReadLine();

			PT.Print("LuaLS Started");

			client = new LspClient(process.StandardOutput.BaseStream, process.StandardInput.BaseStream);
			lock (_lifecycleLock)
			{
				if (_shutdown) throw new OperationCanceledException("Language server session is already closed.");
				_client = client;
				clientRegistered = true;
			}

			using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(InitializationTimeoutSeconds));
			await client.InitializeAsync(_workspacePath, timeout.Token);
			lock (_lifecycleLock)
			{
				if (_shutdown) throw new OperationCanceledException("Language server session closed during initialization.");
				client.PublishDiagnostics += OnPublishDiagnostics;
			}

			PT.Print("Language server initialized at ", _workspacePath);
		}
		catch
		{
			if (processRegistered || clientRegistered)
				Shutdown();
			if (!clientRegistered)
				client?.Dispose();
			if (!processRegistered && process != null)
				StopProcess(process);
			throw;
		}
	}

	private void OnPublishDiagnostics(LspPublishDiagnosticsParams @params)
	{
		string normalizedUri = new Uri(@params.Uri).AbsoluteUri;
		LspClient? client;
		lock (_lifecycleLock)
			client = _client;
		if (client == null || !client.TryGetFullPathFromUri(normalizedUri, out string? fullPath) || fullPath == null)
			return;

		if (@params.Version is int diagnosticVersion)
		{
			lock (_versionLock)
			{
				if (!_versions.TryGetValue(fullPath, out int currentVersion) || currentVersion != diagnosticVersion)
					return;
			}
		}

		// Call publish in main thread
		Callable.From(() =>
		{
			PublishDiagnostics?.Invoke(fullPath, @params.Diagnostics);
		}).CallDeferred();
	}

	public void Shutdown()
	{
		Process? process;
		LspClient? client;
		lock (_lifecycleLock)
		{
			if (_shutdown) return;
			_shutdown = true;
			process = _luaLSProcess;
			_luaLSProcess = null;
			client = _client;
			_client = null;
		}

		client?.Dispose();
		if (process != null) StopProcess(process);
	}

	private static void StopProcess(Process process)
	{
		try
		{
			if (!process.HasExited)
				process.Kill(entireProcessTree: true);
		}
		catch (InvalidOperationException) { }
		catch (Exception ex) { PT.PrintWarn("Could not stop Luau LSP process: ", ex.Message); }
		finally
		{
			process.Dispose();
		}
	}

	public async Task OpenScriptAsync(string scriptPath)
	{
		string content = File.ReadAllText(scriptPath);
		lock (_versionLock) _versions[scriptPath] = 1;
		await GetClient().DidOpenAsync(scriptPath, "luau", content);
	}

	public async Task CloseScriptAsync(string scriptPath)
	{
		lock (_versionLock) _versions.Remove(scriptPath);
		await GetClient().DidCloseAsync(scriptPath);
	}

	public async Task UpdateScriptChangeAsync(string scriptPath, string scriptContent)
	{
		int version;
		lock (_versionLock)
		{
			if (!_versions.ContainsKey(scriptPath)) _versions[scriptPath] = 1;
			version = ++_versions[scriptPath];
		}
		await GetClient().DidChangeAsync(scriptPath, scriptContent, version);
	}

	public async Task<List<CodeEditCompletionItem>> GetCompletionsAsync(CodeEditCompletionContext context, CancellationToken? cancelToken = null)
	{
		LspCompletionItem[]? completionResult = await GetClient().RequestCompletionAsync(
			context.ScriptPath,
			context.CursorLine,
			context.CursorColumn,
			cancelToken ?? CancellationToken.None);

		List<CodeEditCompletionItem> items = [];

		if (completionResult != null)
		{
			foreach (LspCompletionItem item in completionResult)
			{
				CodeEdit.CodeCompletionKind kind = item.Kind switch
				{
					9 => CodeEdit.CodeCompletionKind.Function, // Method
					3 => CodeEdit.CodeCompletionKind.Function, // Function
					21 => CodeEdit.CodeCompletionKind.Constant, // Constant
					7 => CodeEdit.CodeCompletionKind.Class, // Class
					13 => CodeEdit.CodeCompletionKind.Enum, // Enum
					6 => CodeEdit.CodeCompletionKind.Variable, // Variable
					20 => CodeEdit.CodeCompletionKind.Member, // EnumMember
					10 => CodeEdit.CodeCompletionKind.Member, // Property
					5 => CodeEdit.CodeCompletionKind.Member, // Field
					14 => CodeEdit.CodeCompletionKind.PlainText, // Keyword
					_ => CodeEdit.CodeCompletionKind.PlainText,
				};

				items.Add(new()
				{
					DisplayText = item.Label ?? "",
					Kind = kind,
					Detail = item.Detail ?? "",
					InsertText = string.IsNullOrWhiteSpace(item.InsertText) ? item.Label ?? "" : item.InsertText
				});
			}
		}

		return items;
	}

	private LspClient GetClient()
	{
		lock (_lifecycleLock)
			return _client ?? throw new InvalidOperationException("Luau language server is not available.");
	}
}

public struct CodeEditCompletionItem
{
	public string DisplayText { get; set; }
	public CodeEdit.CodeCompletionKind Kind { get; set; }
	public string InsertText { get; set; }
	public string Detail { get; set; }
}

public struct CodeEditCompletionContext
{
	public string ScriptPath { get; set; }
	public string Content { get; set; }
	public int CursorLine { get; set; }
	public int CursorColumn { get; set; }
}
