using Polytoria.Creator.LSP.Schemas;
using Polytoria.Shared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Polytoria.Creator.LSP;

public abstract class LspClientBase : IDisposable
{
	private readonly Stream _input;
	private readonly Stream _output;
	private readonly SemaphoreSlim _writeLock = new(1, 1);
	private readonly object _pendingRequestsLock = new();
	private readonly Dictionary<int, TaskCompletionSource<JsonElement>> _pendingRequests = [];
	private Exception? _readerFailure;
	private int _disposed;
	private const int MaxHeaderBytes = 8192;
	private const int MaxContentBytes = 16 * 1024 * 1024;
	private int _requestId;
	private readonly Task? _readerTask;
	private readonly CancellationTokenSource _cts = new();

	protected LspClientBase(Stream input, Stream output)
	{
		_input = input;
		_output = output;
		_readerTask = Task.Run(ReadMessagesAsync);
	}

#pragma warning disable IL2026 // Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code 
#pragma warning disable IL3050 // Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling. 
	protected async Task<T?> SendRequestAsync<T>(string method, object? parameters = null, CancellationToken cancellationToken = default)
	{
		int id = Interlocked.Increment(ref _requestId);
		TaskCompletionSource<JsonElement> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
		lock (_pendingRequestsLock)
		{
			if (_readerFailure != null)
				throw new IOException("The language server connection is closed.", _readerFailure);
			if (Volatile.Read(ref _disposed) != 0)
				throw new ObjectDisposedException(nameof(LspClientBase));
			_pendingRequests[id] = tcs;
		}

		try
		{
			LspRequest request = new() { Id = id, Method = method, Params = parameters };
			await WriteMessageAsync(request, cancellationToken);

			using CancellationTokenSource combined = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
			JsonElement result = await tcs.Task.WaitAsync(combined.Token);

			return JsonSerializer.Deserialize<T>(result.GetRawText(), LspJsonContext.Default.Options);
		}
		finally
		{
			lock (_pendingRequestsLock)
			{
				if (_pendingRequests.TryGetValue(id, out TaskCompletionSource<JsonElement>? current)
					&& ReferenceEquals(current, tcs))
					_pendingRequests.Remove(id);
			}
		}
	}

	protected Task SendNotificationAsync(string method, object? parameters = null)
	{
		LspNotification notification = new() { Method = method, Params = parameters };
		return WriteMessageAsync(notification, CancellationToken.None);
	}

	protected async Task WriteMessageAsync(object message, CancellationToken cancellationToken)
	{
		await _writeLock.WaitAsync(cancellationToken);
		try
		{
			string json = JsonSerializer.Serialize(message, LspJsonContext.Default.Options);
			byte[] content = Encoding.UTF8.GetBytes(json);
			if (content.Length > MaxContentBytes)
				throw new InvalidDataException($"LSP message exceeds the {MaxContentBytes}-byte limit");
			byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {content.Length}\r\n\r\n");

			await _output.WriteAsync(header, cancellationToken);
			await _output.WriteAsync(content, cancellationToken);
			await _output.FlushAsync(cancellationToken);
		}
		finally
		{
			_writeLock.Release();
		}
	}
#pragma warning restore IL3050 // Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling. 
#pragma warning restore IL2026 // Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code 

	private async Task ReadMessagesAsync()
	{
		byte[] headerBuffer = new byte[MaxHeaderBytes];
		byte[] contentBuffer = new byte[65536];

		try
		{
			while (!_cts.Token.IsCancellationRequested)
			{
				int contentLength = await ReadHeaderAsync(headerBuffer, _cts.Token);
				if (contentLength <= 0) break;

				if (contentLength > MaxContentBytes)
					throw new InvalidDataException($"LSP message exceeds the {MaxContentBytes}-byte limit");
				if (contentLength > contentBuffer.Length)
					contentBuffer = new byte[contentLength];

				int bytesRead = 0;
				while (bytesRead < contentLength)
				{
					int read = await _input.ReadAsync(contentBuffer.AsMemory(bytesRead, contentLength - bytesRead), _cts.Token);
					if (read == 0) return;
					bytesRead += read;
				}

				string json = Encoding.UTF8.GetString(contentBuffer, 0, contentLength);
				ProcessMessage(json);
			}
		}
		catch (Exception ex)
		{
			if (ex is not OperationCanceledException || !_cts.IsCancellationRequested)
				PT.PrintErr($"LSP Reader error: {ex.Message}");
		}
		finally
		{
			FailPendingRequests(new EndOfStreamException("The language server connection closed before replying."));
		}
	}

	private async Task<int> ReadHeaderAsync(byte[] buffer, CancellationToken cancellationToken)
	{
		int pos = 0;

		while (true)
		{
			if (pos >= MaxHeaderBytes)
				throw new InvalidDataException($"LSP header exceeds the {MaxHeaderBytes}-byte limit");
			int read = await _input.ReadAsync(buffer.AsMemory(pos, 1), cancellationToken);
			if (read == 0) return -1;
			pos += read;

			if (pos >= 4 && buffer[pos - 4] == '\r' && buffer[pos - 3] == '\n' && buffer[pos - 2] == '\r' && buffer[pos - 1] == '\n')
			{
				string headerText = Encoding.ASCII.GetString(buffer, 0, pos - 4);
				return ParseContentLength(headerText);
			}
		}
	}

	internal static int ParseContentLength(string headerText)
	{
		int contentLength = -1;
		foreach (string line in headerText.Split('\n'))
		{
			if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) continue;
			if (contentLength >= 0
				|| !int.TryParse(line[15..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out contentLength)
				|| contentLength <= 0 || contentLength > MaxContentBytes)
				throw new InvalidDataException("LSP Content-Length is missing, invalid, or exceeds the message limit");
		}
		if (contentLength < 0)
			throw new InvalidDataException("LSP header did not include Content-Length");
		return contentLength;
	}

	private void ProcessMessage(string json)
	{
		try
		{
			using JsonDocument doc = JsonDocument.Parse(json);
			JsonElement root = doc.RootElement;

			// request from the server to the client?
			if (root.TryGetProperty("method", out JsonElement methodReqProp) &&
				root.TryGetProperty("id", out JsonElement serverRequestId))
			{
				HandleServerRequest(methodReqProp.GetString() ?? "", serverRequestId);
				return;
			}

			// response to a request we made?
			if (root.TryGetProperty("id", out JsonElement idProp) && idProp.ValueKind == JsonValueKind.Number)
			{
				int id = idProp.GetInt32();
				TaskCompletionSource<JsonElement>? tcs;
				lock (_pendingRequestsLock)
					_pendingRequests.TryGetValue(id, out tcs);
				if (tcs != null)
				{
					if (root.TryGetProperty("result", out JsonElement result))
					{
						tcs.TrySetResult(result.Clone());
					}
					else if (root.TryGetProperty("error", out JsonElement error))
					{
						tcs.TrySetException(new Exception($"LSP Error: {error}"));
					}
				}
			}
			// notification from the server?
			else if (root.TryGetProperty("method", out JsonElement methodNoti) && methodNoti.ValueKind == JsonValueKind.String)
			{
				if (root.TryGetProperty("params", out JsonElement param))
				{
					HandleServerNotification(methodNoti.GetString() ?? "", param);
				}
			}
		}
		catch (Exception ex)
		{
			PT.PrintErr($"Error processing LSP message: {ex.Message}");
		}
	}

	// Virtual hooks that derived lsp clients can override
	protected virtual void HandleServerNotification(string method, JsonElement param) { }
	protected virtual void HandleServerRequest(string method, JsonElement id) { }

	public virtual void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		_cts.Cancel();
		if (_readerTask == null || _readerTask.IsCompleted)
			_cts.Dispose();
		else
			_ = _readerTask.ContinueWith(
				_ => _cts.Dispose(),
				CancellationToken.None,
				TaskContinuationOptions.ExecuteSynchronously,
				TaskScheduler.Default);
		GC.SuppressFinalize(this);
	}

	private void FailPendingRequests(Exception exception)
	{
		TaskCompletionSource<JsonElement>[] pending;
		lock (_pendingRequestsLock)
		{
			_readerFailure ??= exception;
			pending = [.. _pendingRequests.Values];
			_pendingRequests.Clear();
		}
		foreach (TaskCompletionSource<JsonElement> completion in pending)
			completion.TrySetException(exception);
	}
}
