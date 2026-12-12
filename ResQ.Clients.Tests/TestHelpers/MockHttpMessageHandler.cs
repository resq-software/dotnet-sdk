/**
 * Copyright 2026 ResQ
 * SPDX-License-Identifier: Apache-2.0
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Net;

namespace ResQ.Clients.Tests.TestHelpers;

/// <summary>
/// Mock HttpMessageHandler for deterministic HTTP client testing.
/// </summary>
/// <remarks>
/// This allows us to test retry logic, circuit breaker behavior, and error handling
/// without making actual HTTP requests. Provides full control over response status codes,
/// content, and delays.
/// </remarks>
public class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new();
    private readonly Queue<Exception> _exceptions = new();
    private readonly List<HttpRequestMessage> _requests = new();
    private readonly List<string?> _requestBodies = new();
    private readonly object _sync = new();
    private readonly bool _completeAsynchronously;

    /// <param name="completeAsynchronously">
    /// When true, every send yields before answering, as a real socket handler does.
    /// A handler that always completes synchronously hides bugs in state that has to
    /// survive an await (the client's credentials, for one).
    /// </param>
    public MockHttpMessageHandler(bool completeAsynchronously = false)
    {
        _completeAsynchronously = completeAsynchronously;
    }

    /// <summary>
    /// All HTTP requests that were sent through this handler.
    /// </summary>
    public IReadOnlyList<HttpRequestMessage> Requests
    {
        get
        {
            lock (_sync)
            {
                return _requests.ToList().AsReadOnly();
            }
        }
    }

    /// <summary>
    /// The body of each request in <see cref="Requests"/>, read when it was sent
    /// (null for a request without content). The client disposes a request's content
    /// once the call returns, so it cannot be read back afterwards.
    /// </summary>
    public IReadOnlyList<string?> RequestBodies
    {
        get
        {
            lock (_sync)
            {
                return _requestBodies.ToList().AsReadOnly();
            }
        }
    }

    /// <summary>
    /// Queues a successful response to be returned for the next request.
    /// </summary>
    public void QueueResponse(HttpStatusCode statusCode, string content = "")
    {
        lock (_sync)
        {
            _responses.Enqueue(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content)
            });
        }
    }

    /// <summary>
    /// Queues a successful JSON response to be returned for the next request.
    /// </summary>
    public void QueueJsonResponse(HttpStatusCode statusCode, string json)
    {
        lock (_sync)
        {
            _responses.Enqueue(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// Queues an exception to be thrown for the next request.
    /// </summary>
    public void QueueException(Exception exception)
    {
        lock (_sync)
        {
            _exceptions.Enqueue(exception);
        }
    }

    /// <summary>
    /// Queues a network timeout exception for the next request.
    /// </summary>
    public void QueueTimeout()
    {
        lock (_sync)
        {
            _exceptions.Enqueue(new TaskCanceledException("Request timed out"));
        }
    }

    /// <summary>
    /// Queues a network error exception for the next request.
    /// </summary>
    public void QueueNetworkError()
    {
        lock (_sync)
        {
            _exceptions.Enqueue(new HttpRequestException("Network error"));
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (_completeAsynchronously)
        {
            await Task.Yield();
        }

        Exception? exception = null;
        HttpResponseMessage? response = null;

        lock (_sync)
        {
            // Store request for verification
            _requests.Add(request);
            _requestBodies.Add(body);

            if (_exceptions.TryDequeue(out var queuedException))
            {
                exception = queuedException;
            }
            else if (_responses.TryDequeue(out var queuedResponse))
            {
                response = queuedResponse;
            }
        }

        if (exception != null)
        {
            throw exception;
        }

        if (response != null)
        {
            return response;
        }

        // Default: 404 Not Found if nothing queued
        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("No response queued")
        };
    }

    /// <summary>
    /// Resets the handler state (clears all queued responses and requests).
    /// </summary>
    public void Reset()
    {
        lock (_sync)
        {
            _responses.Clear();
            _exceptions.Clear();
            _requests.Clear();
            _requestBodies.Clear();
        }
    }
}
