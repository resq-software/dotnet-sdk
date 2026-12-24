<!--
  Copyright 2026 ResQ

  Licensed under the Apache License, Version 2.0 (the "License");
  you may not use this file except in compliance with the License.
  You may obtain a copy of the License at

      http://www.apache.org/licenses/LICENSE-2.0

  Unless required by applicable law or agreed to in writing, software
  distributed under the License is distributed on an "AS IS" BASIS,
  WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
  See the License for the specific language governing permissions and
  limitations under the License.
-->

# HCE fixtures

Each file records one HTTP exchange between `CoordinationHceClient` and the HCE
service. `request` is what the client must send. `response` is the status and JSON
body that HCE's own route handlers returned for exactly that request.

- The `response` halves are generated, never edited by hand. A provider-side test
  replays every `request` against the real HCE app. It rewrites the responses when
  asked to, and otherwise fails when HCE's answer drifts from what is recorded here.
- `request.auth` is `none` (no credentials) or `bearer` (a JWT from `POST /auth/token`).
  The .NET tests check that the client sends exactly those credentials.
- `fixture-api-key` stands in for a configured API key. The generator swaps a real key
  in at replay time, so no credential is stored here.
- `fixture-redacted-jwt` replaces the JWT that HCE minted during the recording.
- The clock is frozen at `2026-01-01T00:00:00Z` while recording, so timestamps are stable.
