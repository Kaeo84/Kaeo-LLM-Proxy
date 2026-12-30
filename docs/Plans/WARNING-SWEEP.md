# Warning & IntelliSense sweep — fixes and deliberate keeps

Sweep of the message-level build/IntelliSense items after the Decision-flow work. Each item was
fixed with the analyzer's recommended method where that method fits the code; where the current
code is better, the reason is recorded here instead of a change.

## Fixed with the recommended method

| Item | Where | Fix |
|------|-------|-----|
| CS8600 / CS8619 | `ChatConfigPage.cs` CheckedTestChannels | `(string)item.Tag` → `item.Tag as string ?? string.Empty` |
| CS8600 | `DashboardEndpoints.Modules.cs` module delete | `entry.Name ?? entry.ModuleId ?? $"module {id}"` |
| CS8602 | `DashboardEndpoints.Mappings.cs` (3 endpoints) | `write.UpstreamUrl!.Trim()` — `ValidateUpstreamUrl` already rejects null/blank before use |
| CS8600 | `TeamCityProvisioner.cs` property-array copy | `foreach (JsonNode? item in existing)` — the enumerator yields nullable nodes |
| CS8602 | `TeamCityModuleTests.cs` build-type asserts | Hoisted `JsonNode first = buildTypes[0]!;` instead of indexing a possibly-null element three times |
| CS8600 | `DecisionFlowRunner.cs` generate/verify targets | `ModelMapping? target = …` — the `?? fast` / `?? strong ?? fast` chains can still be null and are null-checked right after |
| VSTHRD103 | `TeamCityModuleTests.cs`, `WebDashboardEndpointTests.cs` | `cts.Cancel()` → `await cts.CancelAsync()` |
| VSTHRD103 | `RequestBodyCompressionTests.cs` setup | `connection.Open()` / `ExecuteNonQuery()` → `OpenAsync()` / `ExecuteNonQueryAsync()` |
| xUnit1026 | `ModuleVersionTests.cs`, `ModuleSettingsSchemaConformanceTests.cs` | Dropped the unused `name` theory parameter; `AllModules` is now `TheoryData<Func<IKaeoModule>>`. The two conformance theories that used `name` in assertion messages derive it from `module.GetType().Name` |
| WFO3002 | `MainForm.Designer.cs` | `BoldValueFont` moved to the end of the designer partial, after the methods, per the WinForms designer rule |

## Deliberate keeps (current way is better)

| Item | Where | Why it stays |
|------|-------|--------------|
| RS0030 (×12) | `ExtensionSettingsStore.cs`, `McpServerManager.cs`, `ToolWindowViewModel.cs` | The analyzer prefers the JTF-aware `ReentrantSemaphore`, but in the Microsoft.VisualStudio.Threading 17.13 that Community.VisualStudio.Toolkit.17 pulls in, `ReentrantSemaphore` is **abstract** with a `Create(int, JoinableTaskContext, ReentrancyMode)` factory and an `ExecuteAsync` scope API — no plain `Wait`/`Release` mutex surface. These three gates are simple async mutexes with no `JoinableTaskFactory` dependency and no reentrancy, so `SemaphoreSlim(1, 1)` is kept; adopting the factory would add a JTF plumbing cost for zero behavior change. |
| VSTHRD002 | `Program.cs` module-seed scan | The synchronous `Task.Run(…).GetAwaiter().GetResult()` runs before any UI or sync context exists (headless startup path); there is nothing to deadlock against and `Main` is not async. Awaiting would restructure startup for no gain. |
| VSTHRD003 (×6) | `RequestBodyCompressionTests.cs` backfill awaits | The tests deliberately await `AppDatabase.BodyCompressionBackfillTask`, a task started inside the database layer. xUnit runs tests on thread-pool threads with no synchronization context, so the deadlock the analyzer guards against cannot occur; the await is the point of the test. |
| WFO2000 (×3) | `ProxyUsersControl.User`, `ModuleVersionTests.AllModules`, `ModuleSettingsSchemaConformanceTests.AllModules` | Both getters intentionally return a freshly constructed instance: `User` is a snapshot of the editor fields (stable identity would be wrong — the dialog edits it), and the theory data is rebuilt per run by design. Caching would change semantics; a factory method would only rename the getter. |

## Verification

`dotnet build "Kaeo LLM Proxy.slnx"` after the sweep reports only the deliberate keeps above;
the full test suite passes (2214 passed / 1 skipped before the sweep, re-run after).