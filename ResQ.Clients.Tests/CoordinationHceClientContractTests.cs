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
using System.Reflection;
using System.Text.Json.Nodes;
using FluentAssertions;
using ResQ.Clients.Tests.TestHelpers;
using Xunit;

namespace ResQ.Clients.Tests;

/// <summary>
/// Pins <see cref="CoordinationHceClient"/> to HCE's real HTTP surface: each test sends
/// through the client, checks the request against a recorded fixture, and parses the
/// response HCE's own handlers produced for that exact request.
/// </summary>
public class CoordinationHceClientContractTests : IDisposable
{
    private readonly MockHttpMessageHandler _handler;
    private readonly CoordinationHceClient _client;

    public CoordinationHceClientContractTests()
    {
        // Yield on every send, as a socket handler does, so state that must survive an
        // await (the bearer token) is exercised the way production exercises it.
        _handler = new MockHttpMessageHandler(completeAsynchronously: true);
        _client = new CoordinationHceClient("http://localhost:3000", _handler);
    }

    public void Dispose()
    {
        _client.Dispose();
        GC.SuppressFinalize(this);
    }

    // -- POST /auth/token ----------------------------------------------------------

    [Fact]
    public async Task AuthenticateWithApiKeyAsync_PostsAuthToken_WithApiKeyAndDroneId()
    {
        var fixture = Queue("auth-token");

        var ok = await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, droneId: "drone-001");

        ok.Should().BeTrue();
        AssertRequestMatches(0, fixture);
        _handler.Requests[0].Headers.Authorization.Should().BeNull("the token request carries the key in its body");
        _handler.Requests[0].Content!.Headers.ContentType!.MediaType.Should().Be("application/json");
    }

    [Fact]
    public async Task AuthenticateWithApiKeyAsync_WithoutDroneId_OmitsTheFieldInsteadOfSendingNull()
    {
        // HCE's schema has droneId as an optional string: an explicit null fails validation.
        var fixture = Queue("auth-token-service");

        var ok = await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey);

        ok.Should().BeTrue();
        AssertRequestMatches(0, fixture);
        _handler.RequestBodies[0].Should().NotContain("droneId");
    }

    [Fact]
    public async Task AuthenticateWithApiKeyAsync_RejectedKey_ReturnsFalse_AndLaterRequestsCarryNoToken()
    {
        Queue("auth-token");
        Queue("auth-token-invalid-key");
        Queue("health");

        (await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001")).Should().BeTrue();
        (await _client.AuthenticateWithApiKeyAsync("fixture-invalid-api-key")).Should().BeFalse();
        await _client.GetHealthAsync();

        _handler.Requests[2].Headers.Authorization.Should().BeNull("a rejected key must clear the earlier token");
    }

    [Fact]
    public async Task AuthenticateWithApiKeyAsync_FailedCall_ReturnsFalse_AndLaterRequestsCarryNoToken()
    {
        Queue("auth-token");
        (await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001")).Should().BeTrue();

        // The token call never gets an answer: the earlier token must not outlive it.
        _handler.QueueNetworkError();
        (await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001")).Should().BeFalse();

        var fixture = Queue("unauthorized");
        var act = () => _client.SendTelemetryBatchAsync(TelemetryBatch());
        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        _handler.Requests.Should().HaveCount(3, "neither POST is replayed");
        AssertRequestMatches(2, fixture);
    }

    [Fact]
    public async Task AuthenticateWithApiKeyAsync_TokenIsSentOnLaterRequests()
    {
        Queue("auth-token");
        Queue("telemetry-batch");
        Queue("fleet-snapshot");

        await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001");
        await _client.SendTelemetryBatchAsync(TelemetryBatch());
        await _client.GetFleetSnapshotAsync();

        foreach (var request in _handler.Requests.Skip(1))
        {
            request.Headers.Authorization.Should().NotBeNull($"{request.RequestUri} is behind HCE's auth guard");
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.Authorization.Parameter.Should().Be(HceFixture.Token);
        }
    }

    [Fact]
    public async Task AuthenticateWithApiKeyAsync_NullOrBlankKey_Throws()
    {
        await _client.Invoking(c => c.AuthenticateWithApiKeyAsync(null!)).Should().ThrowAsync<ArgumentNullException>();
        await _client.Invoking(c => c.AuthenticateWithApiKeyAsync("  ")).Should().ThrowAsync<ArgumentException>();
        _handler.Requests.Should().BeEmpty();
    }

    // -- POST /v1/telemetry/batch --------------------------------------------------

    [Fact]
    public async Task SendTelemetryBatchAsync_SendsTheBodyHceAccepts()
    {
        Queue("auth-token");
        var fixture = Queue("telemetry-batch");
        await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001");

        await _client.SendTelemetryBatchAsync(TelemetryBatch());

        AssertRequestMatches(1, fixture);
        fixture.Status.Should().Be(HttpStatusCode.OK);
        fixture.ResponseBody!["type"]!.GetValue<string>().Should().Be("batched");
    }

    [Fact]
    public async Task SendTelemetryBatchAsync_WithoutCredentials_SurfacesHce401()
    {
        var fixture = Queue("unauthorized");

        var act = () => _client.SendTelemetryBatchAsync(TelemetryBatch());

        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        AssertRequestMatches(0, fixture);
        _handler.Requests.Should().HaveCount(1, "a 401 is not transient and a POST is never replayed");
    }

    // -- POST /v1/incident ---------------------------------------------------------

    [Fact]
    public async Task ReportIncidentAsync_HceIncidentReport_PostsHceShape_AndParsesAck()
    {
        Queue("auth-token");
        var fixture = Queue("incident");
        await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001");

        var ack = await _client.ReportIncidentAsync(new HceIncidentReport(
            DroneId: "drone-001",
            Confidence: 0.62,
            Location: new LocationDto(34.0525, -118.244, 95),
            Rationale: "smoke plume on the ridge"));

        AssertRequestMatches(1, fixture);
        ack.Status.Should().Be(fixture.ResponseBody!["status"]!.GetValue<string>()).And.Be("acknowledged");
        ack.DroneId.Should().Be(fixture.ResponseBody["id"]!.GetValue<string>()).And.Be("drone-001");
    }

    [Fact]
    public async Task ReportIncidentAsync_HceIncidentReport_WithoutRationale_OmitsIt()
    {
        _handler.QueueJsonResponse(HttpStatusCode.OK, HceFixture.Load("incident").ResponseJson);

        await _client.ReportIncidentAsync(new HceIncidentReport("drone-001", 0.62, new LocationDto(34.0525, -118.244, 95)));

        JsonNode.Parse(_handler.RequestBodies[0]!)!.AsObject().ContainsKey("rationale").Should().BeFalse();
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    [InlineData(double.NaN)]
    public async Task ReportIncidentAsync_HceIncidentReport_ConfidenceOutsideUnitInterval_Throws(double confidence)
    {
        var report = new HceIncidentReport("drone-001", confidence, new LocationDto(34.0, -118.0, 10));

        await _client.Invoking(c => c.ReportIncidentAsync(report)).Should().ThrowAsync<ArgumentOutOfRangeException>();
        _handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ReportIncidentAsync_HceIncidentReport_InvalidDroneOrLocation_Throws()
    {
        await _client.Invoking(c => c.ReportIncidentAsync(new HceIncidentReport(" ", 0.5, new LocationDto(34.0, -118.0, 10))))
            .Should().ThrowAsync<ArgumentException>();
        await _client.Invoking(c => c.ReportIncidentAsync(new HceIncidentReport("d", 0.5, new LocationDto(91.0, -118.0, 10))))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await _client.Invoking(c => c.ReportIncidentAsync(new HceIncidentReport("d", 0.5, new LocationDto(34.0, 181.0, 10))))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        await _client.Invoking(c => c.ReportIncidentAsync(new HceIncidentReport("d", 0.5, null!)))
            .Should().ThrowAsync<ArgumentNullException>();
        _handler.Requests.Should().BeEmpty();
    }

    // -- A failed POST is never sent again --------------------------------------------

    // HCE's incident handler updates fleet state, publishes an event, records an audit-trail
    // entry and queues a mission before it can fail, and the telemetry handler updates fleet
    // state per packet. Replaying either after a 5xx or a dropped connection can repeat all
    // of that, so only reads are retried.

    [Fact]
    public async Task ReportIncidentAsync_HceIncidentReport_ServerError_IsNotReplayed()
    {
        _handler.QueueResponse(HttpStatusCode.InternalServerError);
        _handler.QueueJsonResponse(HttpStatusCode.OK, HceFixture.Load("incident").ResponseJson);

        var act = () => _client.ReportIncidentAsync(new HceIncidentReport("drone-001", 0.9, new LocationDto(34.0525, -118.244, 95)));

        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        _handler.Requests.Should().HaveCount(1, "an incident POST has side effects before HCE can fail");
    }

    [Fact]
    public async Task ReportIncidentAsync_HceIncidentReport_DroppedConnection_IsNotReplayed()
    {
        _handler.QueueNetworkError();
        _handler.QueueJsonResponse(HttpStatusCode.OK, HceFixture.Load("incident").ResponseJson);

        var act = () => _client.ReportIncidentAsync(new HceIncidentReport("drone-001", 0.9, new LocationDto(34.0525, -118.244, 95)));

        await act.Should().ThrowAsync<HttpRequestException>();
        _handler.Requests.Should().HaveCount(1, "HCE may have acted on a request whose answer was lost");
    }

    [Fact]
    public async Task SendTelemetryBatchAsync_ServerError_IsNotReplayed()
    {
        _handler.QueueResponse(HttpStatusCode.ServiceUnavailable);
        _handler.QueueJsonResponse(HttpStatusCode.OK, HceFixture.Load("telemetry-batch").ResponseJson);

        var act = () => _client.SendTelemetryBatchAsync(TelemetryBatch());

        (await act.Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        _handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task AuthenticateWithApiKeyAsync_ServerError_ReturnsFalse_WithoutReplaying()
    {
        _handler.QueueResponse(HttpStatusCode.InternalServerError);
        Queue("auth-token");

        var ok = await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001");

        ok.Should().BeFalse();
        _handler.Requests.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetFleetSnapshotAsync_ServerError_IsRetried()
    {
        // Reads stay retried, so the split above is by method, not a blanket opt-out.
        Queue("auth-token");
        _handler.QueueResponse(HttpStatusCode.ServiceUnavailable);
        var fixture = Queue("fleet-snapshot");
        await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001");

        var snapshot = await _client.GetFleetSnapshotAsync();

        snapshot.TotalDrones.Should().Be(fixture.ResponseBody!["totalDrones"]!.GetValue<int>());
        _handler.Requests.Should().HaveCount(3);
        AssertRequestMatches(2, fixture);
    }

    // -- GET /fleet/ and GET /fleet/:droneId ---------------------------------------

    [Fact]
    public async Task GetFleetSnapshotAsync_GetsTheFleetRoot_AndParsesEveryField()
    {
        Queue("auth-token");
        var fixture = Queue("fleet-snapshot");
        var body = fixture.ResponseBody!;
        await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001");

        var snapshot = await _client.GetFleetSnapshotAsync();

        AssertRequestMatches(1, fixture);
        snapshot.TotalDrones.Should().Be(body["totalDrones"]!.GetValue<int>()).And.BeGreaterThan(0);
        snapshot.Idle.Should().Be(body["idle"]!.GetValue<int>());
        snapshot.OnMission.Should().Be(body["onMission"]!.GetValue<int>());
        snapshot.Returning.Should().Be(body["returning"]!.GetValue<int>());
        snapshot.Offline.Should().Be(body["offline"]!.GetValue<int>());
        snapshot.Degraded.Should().Be(body["degraded"]!.GetValue<int>());
        snapshot.Drones.Should().HaveCount(body["drones"]!.AsArray().Count);
        AssertDroneMatches(snapshot.Drones[0], body["drones"]![0]!);
    }

    [Fact]
    public async Task GetDroneStateAsync_GetsOneDrone_AndParsesEveryField()
    {
        Queue("auth-token");
        var fixture = Queue("fleet-drone");
        await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001");

        var drone = await _client.GetDroneStateAsync("drone-001");

        AssertRequestMatches(1, fixture);
        drone.Should().NotBeNull();
        AssertDroneMatches(drone!, fixture.ResponseBody!);
    }

    [Fact]
    public async Task GetDroneStateAsync_UnknownDrone_ReturnsNull()
    {
        Queue("auth-token");
        var fixture = Queue("fleet-drone-not-found");
        fixture.Status.Should().Be(HttpStatusCode.NotFound);
        await _client.AuthenticateWithApiKeyAsync(HceFixture.ApiKey, "drone-001");

        var drone = await _client.GetDroneStateAsync("no-such-drone");

        drone.Should().BeNull();
        AssertRequestMatches(1, fixture);
        _handler.Requests.Should().HaveCount(2, "a 404 is an answer, not a transient failure");
    }

    [Fact]
    public async Task GetDroneStateAsync_EscapesTheDroneId()
    {
        _handler.QueueJsonResponse(HttpStatusCode.OK, HceFixture.Load("fleet-drone").ResponseJson);

        await _client.GetDroneStateAsync("a b/c");

        _handler.Requests[0].RequestUri!.AbsoluteUri.Should().EndWith("/fleet/a%20b%2Fc");
    }

    [Fact]
    public async Task GetDroneStateAsync_NullOrBlankId_Throws()
    {
        await _client.Invoking(c => c.GetDroneStateAsync(null!)).Should().ThrowAsync<ArgumentNullException>();
        await _client.Invoking(c => c.GetDroneStateAsync("")).Should().ThrowAsync<ArgumentException>();
        _handler.Requests.Should().BeEmpty();
    }

    // -- GET /health ---------------------------------------------------------------

    [Fact]
    public async Task GetHealthAsync_ParsesHceHealthBody()
    {
        var fixture = Queue("health");
        var body = fixture.ResponseBody!;

        var health = await _client.GetHealthAsync();

        AssertRequestMatches(0, fixture);
        health.Status.Should().Be("ok");
        health.Service.Should().Be(body["service"]!.GetValue<string>());
        health.Version.Should().Be(body["version"]!.GetValue<string>());
        health.UptimeSeconds.Should().Be(body["uptime_seconds"]!.GetValue<double>());
        health.Timestamp.Should().Be(DateTimeOffset.Parse(body["timestamp"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
    }

    // -- Superseded methods keep their old behaviour but say what to use instead ----

    // Parameters are listed without a trailing CancellationToken, so the same check fits
    // every copy of the client whether or not a given method takes one.
    [Theory]
    [InlineData(nameof(CoordinationHceClient.AuthenticateAsync), new[] { typeof(string), typeof(string) }, nameof(CoordinationHceClient.AuthenticateWithApiKeyAsync))]
    [InlineData(nameof(CoordinationHceClient.GetFleetStatusAsync), new[] { typeof(string) }, nameof(CoordinationHceClient.GetFleetSnapshotAsync))]
    [InlineData(nameof(CoordinationHceClient.ReportIncidentAsync), new[] { typeof(ReportIncidentRequest) }, nameof(HceIncidentReport))]
    public void SupersededMethods_AreObsolete_AndNameTheirReplacement(string method, Type[] parameters, string replacement)
    {
        var info = typeof(CoordinationHceClient).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .SingleOrDefault(m => m.Name == method && m.GetParameters()
                .Select(p => p.ParameterType)
                .Where(t => t != typeof(CancellationToken))
                .SequenceEqual(parameters));

        info.Should().NotBeNull();
        var obsolete = info!.GetCustomAttribute<ObsoleteAttribute>();
        obsolete.Should().NotBeNull($"{method} does not match HCE's current API");
        obsolete!.IsError.Should().BeFalse("existing callers must keep compiling");
        obsolete.Message.Should().Contain(replacement);
    }

    // -- helpers -------------------------------------------------------------------

    private HceFixture Queue(string name)
    {
        var fixture = HceFixture.Load(name);
        _handler.QueueJsonResponse(fixture.Status, fixture.ResponseJson);
        return fixture;
    }

    private void AssertRequestMatches(int index, HceFixture fixture)
    {
        var request = _handler.Requests[index];
        request.Method.Should().Be(fixture.Method, fixture.Name);
        request.RequestUri!.PathAndQuery.Should().Be(fixture.Path, fixture.Name);

        // HCE answered the recorded request with exactly these credentials: the bearer
        // token it minted, or none at all. A dropped token turns every guarded call into a 401.
        switch (fixture.Auth)
        {
            case "bearer":
                request.Headers.Authorization.Should().NotBeNull($"{fixture.Name} was recorded with a bearer token");
                request.Headers.Authorization!.Scheme.Should().Be("Bearer", fixture.Name);
                request.Headers.Authorization.Parameter.Should().Be(HceFixture.Token, fixture.Name);
                break;
            case "none":
                request.Headers.Authorization.Should().BeNull($"{fixture.Name} was recorded without credentials");
                break;
            default:
                throw new InvalidOperationException($"{fixture.Name}: unknown request.auth '{fixture.Auth}'");
        }

        if (fixture.RequestBody is null)
        {
            _handler.RequestBodies[index].Should().BeNull($"{fixture.Name} has no body");
            return;
        }

        var sent = JsonNode.Parse(_handler.RequestBodies[index]!);
        JsonNode.DeepEquals(sent, fixture.RequestBody).Should().BeTrue(
            $"{fixture.Name}: the client sent {sent?.ToJsonString()} but HCE was recorded accepting {fixture.RequestBody.ToJsonString()}");
    }

    private static void AssertDroneMatches(HceDroneState drone, JsonNode expected)
    {
        drone.DroneId.Should().Be(expected["droneId"]!.GetValue<string>());
        drone.Status.Should().Be(expected["status"]!.GetValue<string>());
        drone.Health.Should().Be(expected["health"]!.GetValue<string>());
        drone.LastSeen.Should().Be(expected["lastSeen"]!.GetValue<long>());
        drone.RegisteredAt.Should().Be(expected["registeredAt"]!.GetValue<long>());
        drone.Battery.Should().Be(expected["battery"]!.GetValue<double>());
        drone.Location.Should().Be(new LocationDto(
            expected["location"]!["latitude"]!.GetValue<double>(),
            expected["location"]!["longitude"]!.GetValue<double>(),
            expected["location"]!["altitude"]!.GetValue<double>()));
    }

    /// <summary>The batch the <c>telemetry-batch</c> fixture recorded HCE accepting.</summary>
    private static TelemetryBatchRequest TelemetryBatch() => new(
        DroneId: "drone-001",
        Packets: new List<TelemetryPacket>
        {
            new("drone-001", 34.0522, -118.2437, 100.0, 85.5, "AUTO", 1767225600000),
            new("drone-001", 34.0523, -118.2436, 101.5, 85.0, "AUTO", 1767225601000),
        });
}
