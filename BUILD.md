# Build and test

```bash
# Build
dotnet build ./odin-core.sln

# Release build -- ALWAYS pass --warnaserror. CI does, so a warning that a Debug or a plain
# Release build merely prints will fail the build there before any test runs.
dotnet build ./odin-core.sln --configuration Release --warnaserror

# Run all tests
dotnet test ./odin-core.sln

# Run a specific test project
dotnet test ./tests/core/Odin.Core.Tests/Odin.Core.Tests.csproj

# Run a single test by fully qualified name
dotnet test --filter "FullyQualifiedName=Namespace.Class.Method"

# Run the identity host server
dotnet run --project src/apps/Odin.Hosting

# Start dev PostgreSQL + Redis (for non-SQLite testing)
docker/start-dev-servers.sh
```

Test framework is **NUnit** across 10 test projects (~2,000+ tests total). Tests are under `tests/` mirroring the `src/` structure. Integration tests in `Odin.Hosting.Tests` (~933 tests, the largest project) use `WebScaffold` for test server setup and pre-built test identities (frodo, sam, pippin, merry `.dotyou.cloud`).

**Note:** `dotnet test` CLI runs in NUnit "Non-Explicit" mode, which excludes `[Explicit]` tests. The CLI total will be lower than Visual Studio Test Explorer's count. This is expected — not missing tests.

**Release builds must use `--warnaserror`.** CI builds Release that way, so warnings are errors
there: a nullable dereference or an `async` method with nothing to await passes locally and fails
CI at the Build step, before a single test runs. To reproduce CI exactly, including its define
constants (note the escaped `%3B` separators -- an unescaped `;` is parsed as a switch and fails):

```bash
dotnet build --configuration Release --warnaserror \
  "-p:DefineConstants=RELEASE%3BTRACE%3BCI_GITHUB%3BCI_LINUX%3BRUN_REDIS_TESTS%3BRUN_S3_TESTS" ./odin-core.sln
```

## Writing integration tests (Odin.Hosting.Tests)

Two test infrastructures exist side by side:

- **`_Universal/`** -- V1 API tests. Uses `OwnerApiClientRedux` which bundles all clients (`DriveRedux`, `Connections`, `DriveManager`) with helpers like `WaitForEmptyOutbox()`, `ProcessInbox()`, `SendReadReceipt()`. Peer-to-peer flows (transfers, read receipts, reactions) are well-supported here.

- **`_V2/`** -- V2 API tests. Uses separate `DriveReaderV2Client` and `DriveWriterV2Client`. These require manual construction:
  1. Create an `OwnerTestCase(targetDrive)` (or `AppTestCase`, `GuestTestCase`)
  2. Call `await callerContext.Initialize(ownerApiClient)` -- **must be called before `GetFactory()`**
  3. Create client: `new DriveReaderV2Client(identity.OdinId, callerContext.GetFactory())`

  V2 clients lack outbox/inbox helpers. For peer-to-peer flows in V2 tests, fall back to `OwnerApiClientRedux.DriveRedux` for `WaitForEmptyOutbox()`, `ProcessInbox()`, and `SendReadReceipt()`, or add the test to an existing `_Universal/` test class where the infrastructure works.

**Peer file transfer pattern** (for tests that send files between identities):
1. Create drives on both sender and recipient with the same `TargetDrive`
2. Create a circle on the recipient granting `DrivePermission.Write` on the target drive
3. Connect: sender sends connection request, recipient accepts into the circle
4. Upload with `TransitOptions { Recipients = [...], AllowDistribution = true }`
5. `WaitForEmptyOutbox()` on sender, then `ProcessInbox()` on recipient
6. Find recipient's copy via `QueryByGlobalTransitId(uploadResult.GlobalTransitIdFileIdentifier)` -- the recipient has a **different FileId** than the sender

**Test identities**: `TestIdentities.Frodo`, `TestIdentities.Samwise`, etc. Each `WebScaffold` instance runs its own server. Test classes that need peer flows must include at least two identities in `RunBeforeAnyTests()`.
