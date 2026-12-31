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

using FluentAssertions;
using ResQ.Simulation;
using Xunit;

namespace ResQ.Simulation.Tests;

public class ScenarioRunnerTests
{
    [Fact]
    public void Constructor_WithValidUrls_ShouldNotThrow()
    {
        var act = () => new ScenarioRunner("http://localhost:3000", "http://localhost:5000");
        act.Should().NotThrow();
    }

    [Fact]
    public void Constructor_WithNullCoordinationUrl_ShouldThrow()
    {
        var act = () => new ScenarioRunner(null!, "http://localhost:5000");
        act.Should().Throw<ArgumentNullException>().WithParameterName("coordinationUrl");
    }

    [Fact]
    public void Constructor_WithNullPlatformUrl_ShouldThrow()
    {
        var act = () => new ScenarioRunner("http://localhost:3000", null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("platformUrl");
    }

    [Fact]
    public void Constructor_WithInvalidCoordinationUrl_ShouldThrow()
    {
        var act = () => new ScenarioRunner("not-a-url", "http://localhost:5000");
        act.Should().Throw<ArgumentException>().WithParameterName("coordinationUrl");
    }

    [Fact]
    public void Constructor_WithInvalidPlatformUrl_ShouldThrow()
    {
        var act = () => new ScenarioRunner("http://localhost:3000", "not-a-url");
        act.Should().Throw<ArgumentException>().WithParameterName("platformUrl");
    }

    [Fact]
    public void Constructor_WithDefaultUrls_ShouldNotThrow()
    {
        var act = () => new ScenarioRunner();
        act.Should().NotThrow();
    }
}
