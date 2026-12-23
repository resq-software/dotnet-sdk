# Copyright 2026 ResQ Systems, Inc.
#
# Licensed under the Apache License, Version 2.0 (the "License");
# you may not use this file except in compliance with the License.
# You may obtain a copy of the License at
#
#     http://www.apache.org/licenses/LICENSE-2.0
#
# Unless required by applicable law or agreed to in writing, software
# distributed under the License is distributed on an "AS IS" BASIS,
# WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
# See the License for the specific language governing permissions and
# limitations under the License.

FROM mcr.microsoft.com/dotnet/sdk:9.0 AS restore
WORKDIR /app

COPY ResQ.Sdk.sln ./
COPY Directory.Build.props Directory.Packages.props global.json ./

# Copy every csproj before copying source so NuGet restore is cached separately
COPY ResQ.Blockchain/*.csproj       ResQ.Blockchain/
COPY ResQ.Clients/*.csproj          ResQ.Clients/
COPY ResQ.Clients.Tests/*.csproj    ResQ.Clients.Tests/
COPY ResQ.Core/*.csproj             ResQ.Core/
COPY ResQ.Protocols/*.csproj        ResQ.Protocols/
COPY ResQ.Simulation/*.csproj       ResQ.Simulation/
COPY ResQ.Storage/*.csproj          ResQ.Storage/
COPY tests/ResQ.Blockchain.Tests/*.csproj  tests/ResQ.Blockchain.Tests/
COPY tests/ResQ.Protocols.Tests/*.csproj   tests/ResQ.Protocols.Tests/
COPY tests/ResQ.Simulation.Tests/*.csproj  tests/ResQ.Simulation.Tests/
COPY tests/ResQ.Storage.Tests/*.csproj     tests/ResQ.Storage.Tests/

# The lock files must arrive with the projects, not with the source. `COPY . .`
# happens in the build stage, after restore, and that build runs --no-restore --
# so without these the image resolves its own graph and the committed locks are
# never consulted here.
COPY ResQ.Blockchain/packages.lock.json       ResQ.Blockchain/
COPY ResQ.Clients/packages.lock.json          ResQ.Clients/
COPY ResQ.Clients.Tests/packages.lock.json    ResQ.Clients.Tests/
COPY ResQ.Core/packages.lock.json             ResQ.Core/
COPY ResQ.Protocols/packages.lock.json        ResQ.Protocols/
COPY ResQ.Simulation/packages.lock.json       ResQ.Simulation/
COPY ResQ.Storage/packages.lock.json          ResQ.Storage/
COPY tests/ResQ.Blockchain.Tests/packages.lock.json  tests/ResQ.Blockchain.Tests/
COPY tests/ResQ.Protocols.Tests/packages.lock.json   tests/ResQ.Protocols.Tests/
COPY tests/ResQ.Simulation.Tests/packages.lock.json  tests/ResQ.Simulation.Tests/
COPY tests/ResQ.Storage.Tests/packages.lock.json     tests/ResQ.Storage.Tests/

# --locked-mode fails the build if a lock no longer matches its project, rather
# than quietly resolving something else. That is the point of committing them.
RUN dotnet restore --locked-mode

# ── Stage 2: build ───────────────────────────────────────────────────────────
FROM restore AS build
COPY . .
RUN dotnet build -c Release --no-restore

# ── Stage 3: test runner ─────────────────────────────────────────────────────
FROM build AS test
RUN dotnet test -c Release --no-build \
    --logger "console;verbosity=normal" \
    --results-directory /app/TestResults

# ── Stage 4: pack NuGet artifacts ────────────────────────────────────────────
FROM build AS pack
RUN dotnet pack -c Release --no-build --output /app/artifacts

# Default target: run tests
FROM test