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

using System.Text;
using System.Text.Json;

namespace ResQ.Core;

/// <summary>
/// Client for the coordination service.
/// </summary>
/// <remarks>
/// Provides methods for sending telemetry and reporting detections to the
/// coordination service.
/// </remarks>
/// <example>
/// <code>
/// var client = new CoordinationClient("http://localhost:3000");
///
/// var success = await client.SendTelemetryAsync(telemetryPacket);
/// if (success)
/// {
///     Console.WriteLine("Telemetry sent successfully");
/// }
/// </code>
/// </example>
public sealed class CoordinationClient : IDisposable
{
    private readonly HttpClient _httpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="CoordinationClient"/> class.
    /// </summary>
    /// <param name="baseUrl">Base URL of the coordination service service.</param>
    public CoordinationClient(string baseUrl = "http://localhost:3000")
    {
        _httpClient = new HttpClient { BaseAddress = new Uri(baseUrl) };
    }

    /// <summary>
    /// Sends telemetry data from a drone to the coordination service service.
    /// </summary>
    /// <param name="packet">The telemetry packet to send.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if the telemetry was accepted.</returns>
    public async Task<bool> SendTelemetryAsync(
        TelemetryPacket packet,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet, nameof(packet));

        var json = JsonSerializer.Serialize(packet);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _httpClient.PostAsync("/api/v1/telemetry", content, ct)
            .ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    /// <summary>
    /// Reports a critical detection to the coordination service service.
    /// </summary>
    /// <param name="detection">The detection to report.</param>
    /// <param name="droneId">ID of the drone that made the detection.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if the report was accepted.</returns>
    public async Task<bool> ReportDetectionAsync(
        Detection detection,
        string droneId,
        CancellationToken ct = default)
    {
        // P5-F02: validate inputs before serialization
        ArgumentNullException.ThrowIfNull(detection, nameof(detection));
        ArgumentNullException.ThrowIfNull(droneId, nameof(droneId));

        var payload = new { detection, droneId };
        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var response = await _httpClient.PostAsync("/api/v1/incidents/report", content, ct)
            .ConfigureAwait(false);
        return response.IsSuccessStatusCode;
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();
}

/// <summary>
/// Client for the analytics service.
/// </summary>
/// <remarks>
/// Provides access to predictive alerts and risk assessments from the
/// analytics service.
/// </remarks>
/// <example>
/// <code>
/// var client = new AnalyticsClient("http://localhost:8000");
///
/// var alerts = await client.GetPreAlertsAsync("sector-7");
/// foreach (var alert in alerts)
/// {
///     Console.WriteLine($"Alert: {alert.PredictedDisasterType} ({alert.Probability:P})");
/// }
/// </code>
/// </example>
public sealed class AnalyticsClient : IDisposable
{
    private readonly HttpClient _httpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="AnalyticsClient"/> class.
    /// </summary>
    /// <param name="baseUrl">Base URL of the analytics service service.</param>
    public AnalyticsClient(string baseUrl = "http://localhost:8000")
    {
        _httpClient = new HttpClient { BaseAddress = new Uri(baseUrl) };
    }

    /// <summary>
    /// Gets current pre-alerts, optionally filtered by sector.
    /// </summary>
    /// <param name="sectorId">Optional sector filter.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>List of active pre-alerts.</returns>
    public async Task<List<PreAlert>> GetPreAlertsAsync(
        string? sectorId = null,
        CancellationToken ct = default)
    {
        var url = sectorId != null
            ? $"/api/v1/alerts?sector={Uri.EscapeDataString(sectorId)}"
            : "/api/v1/alerts";

        var response = await _httpClient.GetAsync(url, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<List<PreAlert>>(json) ?? new();
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();
}

/// <summary>
/// Client for the planning service.
/// </summary>
/// <remarks>
/// Provides access to deployment strategies and recommendations
/// from the planning service.
/// </remarks>
/// <example>
/// <code>
/// var client = new PlanningClient("http://localhost:9000");
///
/// var strategy = await client.RequestStrategyAsync("scenario-001");
/// Console.WriteLine($"Coverage: {strategy.EstimatedCoveragePercent:F1}%");
/// </code>
/// </example>
public sealed class PlanningClient : IDisposable
{
    private readonly HttpClient _httpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="PlanningClient"/> class.
    /// </summary>
    /// <param name="baseUrl">Base URL of the planning service service.</param>
    public PlanningClient(string baseUrl = "http://localhost:9000")
    {
        _httpClient = new HttpClient { BaseAddress = new Uri(baseUrl) };
    }

    /// <summary>
    /// Requests a deployment strategy for a scenario.
    /// </summary>
    /// <param name="scenarioId">ID of the scenario to optimize.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The deployment strategy.</returns>
    public async Task<OptimizationStrategy> RequestStrategyAsync(
        string scenarioId,
        CancellationToken ct = default)
    {
        var response = await _httpClient.GetAsync(
            $"/api/v1/strategies/{Uri.EscapeDataString(scenarioId)}", ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<OptimizationStrategy>(json)
            ?? throw new InvalidOperationException("Failed to parse strategy");
    }

    /// <inheritdoc />
    public void Dispose() => _httpClient.Dispose();
}
