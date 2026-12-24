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
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace ResQ.Clients;

/// <summary>
/// HTTP client for coordination-hce (Node.js/Elysia) service.
/// Provides methods to authenticate, send telemetry, report incidents, and read fleet state.
/// Inherits resilience patterns from <see cref="BaseServiceClient"/>.
/// </summary>
/// <remarks>
/// HCE guards <c>/fleet</c> and <c>/v1/*</c>: call <see cref="AuthenticateWithApiKeyAsync"/>
/// first, and the JWT it obtains is sent as a bearer token on every later request made
/// through this instance. <c>/health</c> is public. HCE reports errors as a JSON body
/// (<c>{ "error": ..., "code": ... }</c>) with a 4xx/5xx status, which surfaces here as an
/// <see cref="HttpRequestException"/> carrying <see cref="HttpRequestException.StatusCode"/>.
/// </remarks>
public class CoordinationHceClient : BaseServiceClient
{
    protected override string ServiceName => "Coordination HCE";

    public CoordinationHceClient(string baseUrl = "http://localhost:3000", HttpMessageHandler? handler = null, ILogger? logger = null)
        : base(baseUrl, handler, logger)
    {
    }

    /// <summary>
    /// Exchanges an HCE API key for a JWT (<c>POST /auth/token</c>) and sends that token as a
    /// bearer credential on every later request made through this client.
    /// </summary>
    /// <param name="apiKey">An API key configured on HCE.</param>
    /// <param name="droneId">
    /// Optional. With a drone id HCE issues a drone-role token for that drone; without one,
    /// a service-role token. HCE decides the role from the key, never from the caller.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>
    /// True when HCE issued a token. False when HCE rejected the key (401) or the call
    /// failed; any token from an earlier call is then cleared.
    /// </returns>
    public async Task<bool> AuthenticateWithApiKeyAsync(string apiKey, string? droneId = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);

        try
        {
            // POST: timeout + circuit breaker, never replayed.
            using var response = await SendAsync(
                HttpMethod.Post,
                "/auth/token",
                JsonContent.Create(new HceTokenRequest(apiKey, droneId)),
                ct,
                includeAuthorization: false)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                AuthorizationHeader = null;
                return false;
            }

            var result = await response.Content.ReadFromJsonAsync<HceTokenResponse>(ct)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(result?.Token))
            {
                AuthorizationHeader = null;
                return false;
            }

            AuthorizationHeader = new AuthenticationHeaderValue("Bearer", result.Token);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Never keep a stale credential once a re-authentication has failed.
            AuthorizationHeader = null;
            Logger.LogWarning(ex, "[{ServiceName}] Token request failed", ServiceName);
            return false;
        }
    }

    /// <summary>
    /// Superseded. Posts a username and password to <c>/auth/login</c>, which HCE does not serve.
    /// </summary>
    /// <remarks>
    /// Behaviour is unchanged from earlier releases. Against current HCE it always returns
    /// false (HCE answers 404). Use <see cref="AuthenticateWithApiKeyAsync"/>.
    /// </remarks>
    [Obsolete("HCE has no POST /auth/login and takes no username/password, so this always returns false against current HCE. Use AuthenticateWithApiKeyAsync(apiKey, droneId), which calls POST /auth/token.")]
    public async Task<bool> AuthenticateAsync(string username, string password, CancellationToken ct = default)
    {
        // F-P9-02: fail fast on null credentials
        ArgumentNullException.ThrowIfNull(username, nameof(username));
        ArgumentNullException.ThrowIfNull(password, nameof(password));

        try
        {
            // F-P9-01: route through resilience pipeline (10s timeout + circuit breaker, no retry)
            var response = await ExecuteWithResilienceAsync(
                HttpMethod.Post,
                token => Http.PostAsJsonAsync("/auth/login", new { username, password }, token),
                ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                // P6-SI-01: clear stale credentials on 401/403 — symmetric with exception path
                AuthorizationHeader = null;
                return false;
            }

            var result = await response.Content.ReadFromJsonAsync<AuthResponse>()
                .ConfigureAwait(false);
            var jwtToken = result?.Token;

            if (jwtToken != null)
            {
                AuthorizationHeader = new AuthenticationHeaderValue("Bearer", jwtToken);
            }
            else
            {
                // Clear any stale token from a previous successful auth
                AuthorizationHeader = null;
            }

            return jwtToken != null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // P4-SI-01: clear stale token on any auth failure so subsequent requests
            // don't silently use an expired/revoked credential
            AuthorizationHeader = null;
            return false;
        }
    }

    /// <summary>
    /// Sends a batch of telemetry packets (<c>POST /v1/telemetry/batch</c>, bearer token required).
    /// Uses timeout and circuit-breaker handling without replaying the mutation on failure.
    /// </summary>
    /// <remarks>
    /// HCE reads each packet's drone id, timestamp (Unix milliseconds), position, altitude
    /// and battery. It ignores the batch-level <see cref="TelemetryBatchRequest.DroneId"/>,
    /// <see cref="TelemetryPacket.FlightMode"/> and <see cref="TelemetryBatchRequest.Detections"/>.
    /// Throws <see cref="HttpRequestException"/> on a non-2xx answer (401 without a token).
    /// </remarks>
    public async Task SendTelemetryBatchAsync(TelemetryBatchRequest batch, CancellationToken ct = default)
    {
        // Input validation
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(batch.DroneId);

        if (string.IsNullOrWhiteSpace(batch.DroneId))
        {
            throw new ArgumentException("DroneId cannot be empty", nameof(batch.DroneId));
        }

        if (batch.Packets == null || batch.Packets.Count == 0)
        {
            throw new ArgumentException("Packets cannot be null or empty", nameof(batch.Packets));
        }

        var response = await SendAsync(
            HttpMethod.Post,
            "/v1/telemetry/batch",
            JsonContent.Create(batch),
            ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Reports a detected incident (<c>POST /v1/incident</c>, bearer token required).
    /// Uses timeout and circuit-breaker handling without replaying the mutation on failure.
    /// </summary>
    /// <returns>HCE's acknowledgement, which echoes the reporting drone's id.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Confidence outside 0..1, or a coordinate outside its range or not finite.
    /// </exception>
    public async Task<HceIncidentAck> ReportIncidentAsync(HceIncidentReport report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(report.DroneId, nameof(report.DroneId));
        ArgumentNullException.ThrowIfNull(report.Location, nameof(report.Location));

        // Written as !(in range) so NaN is rejected too.
        if (!(report.Confidence >= 0.0 && report.Confidence <= 1.0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(report.Confidence), report.Confidence, "Confidence must be between 0 and 1");
        }

        if (!(report.Location.Latitude >= -90.0 && report.Location.Latitude <= 90.0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(report.Location.Latitude), report.Location.Latitude,
                "Latitude must be between -90 and 90 degrees");
        }

        if (!(report.Location.Longitude >= -180.0 && report.Location.Longitude <= 180.0))
        {
            throw new ArgumentOutOfRangeException(
                nameof(report.Location.Longitude), report.Location.Longitude,
                "Longitude must be between -180 and 180 degrees");
        }

        if (!double.IsFinite(report.Location.Altitude))
        {
            throw new ArgumentOutOfRangeException(
                nameof(report.Location.Altitude), report.Location.Altitude, "Altitude must be finite");
        }

        using var response = await SendAsync(
            HttpMethod.Post,
            "/v1/incident",
            JsonContent.Create(report),
            ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<HceIncidentAck>(ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Incident ack was null");
    }

    /// <summary>
    /// Superseded. Posts an incident shape HCE no longer accepts.
    /// </summary>
    /// <remarks>
    /// Behaviour is unchanged from earlier releases. HCE's <c>POST /v1/incident</c> takes
    /// <c>{ drone_id, confidence, rationale?, location }</c> and answers this body with 400.
    /// Use <see cref="ReportIncidentAsync(HceIncidentReport, CancellationToken)"/>.
    /// </remarks>
    [Obsolete("HCE's POST /v1/incident takes { drone_id, confidence, rationale?, location } and rejects this shape with 400. Use ReportIncidentAsync(HceIncidentReport).")]
    public async Task<IncidentAck> ReportIncidentAsync(ReportIncidentRequest incident, CancellationToken ct = default)
    {
        // Input validation
        ArgumentNullException.ThrowIfNull(incident);
        ArgumentNullException.ThrowIfNull(incident.Location);

        // Validate latitude bounds (-90 to 90)
        if (incident.Location.Latitude < -90.0 || incident.Location.Latitude > 90.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(incident.Location.Latitude),
                incident.Location.Latitude,
                "Latitude must be between -90 and 90 degrees");
        }

        // Validate longitude bounds (-180 to 180)
        if (incident.Location.Longitude < -180.0 || incident.Location.Longitude > 180.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(incident.Location.Longitude),
                incident.Location.Longitude,
                "Longitude must be between -180 and 180 degrees");
        }

        var response = await SendAsync(
            HttpMethod.Post,
            "/v1/incident",
            JsonContent.Create(incident),
            ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<IncidentAck>(cancellationToken: ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Incident ack was null");
    }

    /// <summary>
    /// Gets the whole fleet: per-status counts and every drone's state
    /// (<c>GET /fleet/</c>, bearer token required).
    /// Includes retry logic for transient read failures.
    /// </summary>
    public async Task<HceFleetSnapshot> GetFleetSnapshotAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, "/fleet/", cancellationToken: ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<HceFleetSnapshot>(ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Fleet snapshot was null");
    }

    /// <summary>
    /// Gets one drone's state (<c>GET /fleet/{droneId}</c>, bearer token required).
    /// Includes retry logic for transient read failures.
    /// </summary>
    /// <returns>The drone's state, or null when HCE does not know the drone (404).</returns>
    public async Task<HceDroneState?> GetDroneStateAsync(string droneId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(droneId);

        using var response = await SendAsync(
            HttpMethod.Get,
            $"/fleet/{Uri.EscapeDataString(droneId)}",
            cancellationToken: ct)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<HceDroneState>(ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Drone state was null");
    }

    /// <summary>
    /// Superseded. Reads <c>GET /fleet/{fleetId}</c> as if HCE served fleets by id.
    /// </summary>
    /// <remarks>
    /// Behaviour is unchanged from earlier releases. HCE has no fleet-by-id endpoint:
    /// <c>GET /fleet/{id}</c> returns one drone's state, and 404 for any id that is not a
    /// drone, so this call fails against current HCE. Use <see cref="GetFleetSnapshotAsync"/>
    /// for the whole fleet or <see cref="GetDroneStateAsync"/> for one drone.
    /// </remarks>
    [Obsolete("HCE has no fleet-by-id endpoint: GET /fleet/{id} returns one drone's state (404 for any other id). Use GetFleetSnapshotAsync() for the whole fleet, or GetDroneStateAsync(droneId) for one drone.")]
    public async Task<FleetStatus> GetFleetStatusAsync(string fleetId, CancellationToken ct = default)
    {
        // P5-F01: validate and URL-encode fleetId
        ArgumentNullException.ThrowIfNull(fleetId);
        if (string.IsNullOrWhiteSpace(fleetId))
            throw new ArgumentException("fleetId cannot be empty", nameof(fleetId));

        var response = await SendAsync(
            HttpMethod.Get,
            $"/fleet/{Uri.EscapeDataString(fleetId)}",
            cancellationToken: ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<FleetStatus>(cancellationToken: ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Fleet status was null");
    }

    /// <summary>
    /// Gets HCE health status (<c>GET /health</c>, public).
    /// Includes retry logic for transient read failures.
    /// </summary>
    /// <remarks>
    /// When HCE is unhealthy it answers 503 with status <c>"unhealthy"</c>; after the read
    /// retries this throws <see cref="HttpRequestException"/> with that status code.
    /// </remarks>
    public async Task<HceHealthResponse> GetHealthAsync(CancellationToken ct = default)
    {
        var response = await SendAsync(HttpMethod.Get, "/health", cancellationToken: ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<HceHealthResponse>(cancellationToken: ct)
            .ConfigureAwait(false);
        return result ?? throw new InvalidOperationException("Health response was null");
    }
}

/// <summary>
/// Response read by the superseded <see cref="CoordinationHceClient.AuthenticateAsync"/>.
/// </summary>
public record AuthResponse(string Token);

/// <summary>Body of HCE's <c>POST /auth/token</c>.</summary>
/// <param name="ApiKey">An API key configured on HCE.</param>
/// <param name="DroneId">Optional; left out of the body when null (HCE rejects an explicit null).</param>
internal sealed record HceTokenRequest(
    [property: JsonPropertyName("apiKey")] string ApiKey,
    [property: JsonPropertyName("droneId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DroneId);

/// <summary>Answer of HCE's <c>POST /auth/token</c>.</summary>
/// <param name="Token">The signed JWT.</param>
/// <param name="ExpiresIn">Lifetime in seconds.</param>
/// <param name="TokenType">Always <c>"Bearer"</c>.</param>
internal sealed record HceTokenResponse(
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("expires_in")] long ExpiresIn,
    [property: JsonPropertyName("token_type")] string TokenType);

/// <summary>
/// Request containing a batch of telemetry packets from a drone.
/// </summary>
/// <param name="DroneId">
/// The drone sending the batch. Validated here, but HCE ignores it and reads each
/// packet's own <see cref="TelemetryPacket.DroneId"/>.
/// </param>
/// <param name="Packets">List of telemetry packets in this batch.</param>
/// <param name="Detections">
/// Optional list of AI detections. HCE's telemetry endpoint ignores them; report a
/// detection with <see cref="CoordinationHceClient.ReportIncidentAsync(HceIncidentReport, CancellationToken)"/>.
/// </param>
public record TelemetryBatchRequest(
    string DroneId,
    List<TelemetryPacket> Packets,
    List<Detection>? Detections = null
);

/// <summary>
/// A single telemetry packet from a drone.
/// </summary>
/// <param name="DroneId">Unique identifier of the drone (required by HCE per-packet schema).</param>
/// <param name="Latitude">Latitude in decimal degrees.</param>
/// <param name="Longitude">Longitude in decimal degrees.</param>
/// <param name="Altitude">Altitude in meters above sea level.</param>
/// <param name="Battery">Battery percentage (0-100).</param>
/// <param name="FlightMode">
/// Current flight mode (e.g., "IDLE", "ARMED", "AUTO"). Sent, but HCE's packet schema has
/// no flight mode and ignores it.
/// </param>
/// <param name="Timestamp">
/// Unix time in milliseconds. HCE windows packets and stamps altitude violations in
/// milliseconds, so a value in seconds lands in January 1970.
/// </param>
public record TelemetryPacket(
    string DroneId,
    double Latitude,
    double Longitude,
    double Altitude,
    double Battery,
    string FlightMode,
    long Timestamp
);

/// <summary>
/// A detection result from the drone's AI system.
/// </summary>
/// <param name="Type">Type of detection (e.g., "FIRE", "FLOOD", "PERSON").</param>
/// <param name="Confidence">AI confidence score (0.0 to 1.0).</param>
/// <param name="Location">Geographic location of the detection.</param>
/// <param name="Timestamp">Unix timestamp when detection occurred.</param>
public record Detection(
    string Type,
    double Confidence,
    LocationDto Location,
    long Timestamp
);

/// <summary>
/// Incident report for HCE's <c>POST /v1/incident</c>.
/// </summary>
/// <param name="DroneId">The drone that detected the incident (sent as <c>drone_id</c>).</param>
/// <param name="Confidence">
/// Detection confidence, 0 to 1. Above 0.85 HCE treats the incident as high-confidence
/// and dispatches the reporting drone to investigate.
/// </param>
/// <param name="Location">Where the incident is; altitude in metres.</param>
/// <param name="Rationale">Optional free-text reason; left out of the body when null.</param>
public sealed record HceIncidentReport(
    [property: JsonPropertyName("drone_id")] string DroneId,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("location")] LocationDto Location,
    [property: JsonPropertyName("rationale"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Rationale = null);

/// <summary>
/// HCE's acknowledgement of an <see cref="HceIncidentReport"/>.
/// </summary>
/// <param name="Status">Always <c>"acknowledged"</c> on success.</param>
/// <param name="DroneId">
/// The reporting drone's id, echoed back in HCE's <c>id</c> field. HCE does not assign
/// incident ids.
/// </param>
public sealed record HceIncidentAck(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("id")] string DroneId);

/// <summary>
/// One drone's state as HCE tracks it (<c>GET /fleet/{droneId}</c>, and each entry of
/// <see cref="HceFleetSnapshot.Drones"/>).
/// </summary>
public sealed record HceDroneState
{
    [JsonPropertyName("droneId")]
    public required string DroneId { get; init; }

    /// <summary><c>idle</c>, <c>on_mission</c>, <c>returning</c>, <c>offline</c> or <c>degraded</c>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    /// <summary><c>nominal</c>, <c>warning</c> or <c>critical</c>.</summary>
    [JsonPropertyName("health")]
    public required string Health { get; init; }

    /// <summary>When HCE last heard from the drone, Unix milliseconds.</summary>
    [JsonPropertyName("lastSeen")]
    public required long LastSeen { get; init; }

    /// <summary>When the drone first appeared in the fleet, Unix milliseconds.</summary>
    [JsonPropertyName("registeredAt")]
    public required long RegisteredAt { get; init; }

    /// <summary>Last reported position, or null before the first one.</summary>
    [JsonPropertyName("location")]
    public LocationDto? Location { get; init; }

    /// <summary>Battery percentage (0-100), or null before the first report.</summary>
    [JsonPropertyName("battery")]
    public double? Battery { get; init; }

    /// <summary>The mission the drone is assigned to, if any.</summary>
    [JsonPropertyName("currentMission")]
    public string? CurrentMission { get; init; }

    /// <summary>Whether the drone is broadcasting Remote ID; null when unknown.</summary>
    [JsonPropertyName("remoteIdActive")]
    public bool? RemoteIdActive { get; init; }

    /// <summary>Whether a Remote ID module is fitted; null when unknown.</summary>
    [JsonPropertyName("ridModulePresent")]
    public bool? RidModulePresent { get; init; }

    /// <summary>Free-form metadata HCE keeps for the drone.</summary>
    [JsonPropertyName("metadata")]
    public IReadOnlyDictionary<string, JsonElement>? Metadata { get; init; }
}

/// <summary>
/// The whole fleet as HCE tracks it (<c>GET /fleet/</c>).
/// </summary>
public sealed record HceFleetSnapshot
{
    [JsonPropertyName("totalDrones")]
    public required int TotalDrones { get; init; }

    [JsonPropertyName("idle")]
    public required int Idle { get; init; }

    [JsonPropertyName("onMission")]
    public required int OnMission { get; init; }

    [JsonPropertyName("returning")]
    public required int Returning { get; init; }

    [JsonPropertyName("offline")]
    public required int Offline { get; init; }

    [JsonPropertyName("degraded")]
    public required int Degraded { get; init; }

    [JsonPropertyName("drones")]
    public required IReadOnlyList<HceDroneState> Drones { get; init; }
}

/// <summary>
/// Request read by the superseded
/// <see cref="CoordinationHceClient.ReportIncidentAsync(ReportIncidentRequest, CancellationToken)"/>.
/// HCE rejects this shape; use <see cref="HceIncidentReport"/>.
/// </summary>
/// <param name="IncidentType">Type of incident (e.g., "FIRE", "FLOOD").</param>
/// <param name="Severity">Severity level (e.g., "LOW", "MEDIUM", "HIGH", "CRITICAL").</param>
/// <param name="Location">Geographic location of the incident.</param>
/// <param name="Description">Optional human-readable description.</param>
public record ReportIncidentRequest(
    string IncidentType,
    string Severity,
    LocationDto Location,
    string? Description
);

/// <summary>
/// Response read by the superseded
/// <see cref="CoordinationHceClient.ReportIncidentAsync(ReportIncidentRequest, CancellationToken)"/>.
/// </summary>
/// <param name="IncidentId">Unique identifier for the reported incident.</param>
/// <param name="Status">Current status of the incident.</param>
public record IncidentAck(
    string IncidentId,
    string Status
);

/// <summary>
/// Response read by the superseded <see cref="CoordinationHceClient.GetFleetStatusAsync"/>.
/// HCE serves no such shape; see <see cref="HceFleetSnapshot"/>.
/// </summary>
/// <param name="FleetId">Unique identifier for the fleet.</param>
/// <param name="ActiveDrones">Number of currently active drones in the fleet.</param>
/// <param name="TotalMissions">Total number of missions completed by the fleet.</param>
public record FleetStatus(
    string FleetId,
    int ActiveDrones,
    int TotalMissions
);

/// <summary>
/// Health check response from HCE service (<c>GET /health</c>).
/// </summary>
/// <param name="Status">
/// <c>"ok"</c>, or <c>"unhealthy"</c> (which HCE sends with a 503, surfaced by
/// <see cref="CoordinationHceClient.GetHealthAsync"/> as an exception).
/// </param>
public record HceHealthResponse(string Status)
{
    /// <summary>The answering service's name.</summary>
    [JsonPropertyName("service")]
    public string? Service { get; init; }

    /// <summary>The answering service's version.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; init; }

    /// <summary>When HCE produced the answer.</summary>
    [JsonPropertyName("timestamp")]
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary>Seconds since the HCE process started.</summary>
    [JsonPropertyName("uptime_seconds")]
    public double? UptimeSeconds { get; init; }

    /// <summary>Per-dependency health detail, as HCE reports it.</summary>
    [JsonPropertyName("dependencies")]
    public IReadOnlyDictionary<string, JsonElement>? Dependencies { get; init; }
}
