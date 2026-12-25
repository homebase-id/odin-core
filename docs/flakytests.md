# Flaky and environment-sensitive tests

A register of tests that fail intermittently, or fail only in certain environments, so the
same investigation is not repeated every time one goes red.

**Record every intermittent failure here, always** — including ones that "probably just need a
re-run". A test nobody has written down is a test everyone re-investigates.

Before assuming a red test is your change: check this file, then confirm by running the test on
a clean tree (`git stash`), and by checking whether recent runs on `main` pass.

## Tests on the live network are `[Explicit]`

A test that reaches the real network (public DNS, a public website, google.com) fails whenever that
network does, so it is marked `[Explicit("Live network: ...")]`: `dotnet test` and CI skip it, and it
runs only when asked for by name. Done for 30 tests on 2026-10-26 (branch
`live-network-tests-explicit`); a new one gets the same mark. A test that only needs DNS for a
fixed name (the link extractor's `IsUrlSafe` resolving `example.com`) counts: it can run offline once
the resolver can be swapped in the test.

## How to add an entry

Name the test by its fully-qualified name, say **where** it fails (CI OS/db matrix, or local
only), what the failure looks like, and — critically — the evidence that it is *not* caused by
whatever change was in flight. If the cause is known, say it; if not, say that plainly rather
than guessing.

---

## `Odin.Hosting.Tests.V2.Ported.Admin.AdminControllerTest`

- `ItShouldSupersedeTheTenantEndpoint`

**Where:** CI, `ubuntu/sqlite/release`, PR #2224 commit `34d68ccc8`, run 46178752674, 2026-11-28. `main` at the
#2222 merge (`3000a32b0`) passed it.

**Symptom:** `Assert.That(frodoMetrics.RegistrationSize, Is.EqualTo(tenant.RegistrationSize))`, expected 1585400, was
1585448: the two endpoints, read one after the other, saw frodo's registration folder 48 bytes apart.

**Cause, fixed:** since #2222 an upload's staged copy is deleted in the background, after the answer. The fixture's
`CreatePayload` uploads the 37-byte string "What is happening with the encoding!?", 48 bytes once encrypted, and the
size checks right after it read the registration folder, which holds the upload folder. Whether a read counts the
staged copy depends on when the deleter gets to it. `CreatePayload` now waits for the queued deletes
(`V2Fixture.StagedDeletesDoneAsync`) before the test reads any size.

## `Odin.Services.Tests.Dns.Health.DnsHealthServiceTest`

- `ItShouldReportBrokenMailRecordsAsNeedingAttention`
- `ItShouldSplitOptionalRecordsIntoMailRecords`

**Where:** local only. Both pass on CI (verified on the windows/sqlite/debug job of run
32957912470).

**Symptom:** fail when run under a broad filter (`dotnet test --filter "FullyQualifiedName~Mail"`),
pass when run under `--filter "FullyQualifiedName~DnsHealthServiceTest"`. One asserts an
attention count of 1 and gets 0; the other throws inside `CheckOptionalWwwAsync`.

**Not caused by the change in flight:** reproduced on a clean tree by stashing (2026-08-26),
and unaffected by whether the local dev server is running.

**Cause (found 2026-10-07, fixed in #1883):** not DNS. NUnit ran every test on one fixture
instance, so mock setups made by one test (an authority for the www probe, DKIM keys) leaked into
the tests that ran after it, and which tests ran first depended on the filter. With nothing set
up, `LookupDomainAuthorityAsync` returned null and `CheckOptionalWwwAsync` threw. Fixed with
`[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]` and explicit defaults in `[SetUp]`. If these
fail again, it is something new.

---

## `Odin.SetupHelper.Tests.TcpProbeTests`

- `ItShouldCacheConnectionResults`
- `ItShouldConnectToHttpsPortAndGetExpectedResponse`

**Where:** CI, `ubuntu/sqlite/release` (PR #1887, run 37613705154, 2026-10-07).

**Symptom:** `Assert.That(connected, Is.True)`, but was `False`, for both, about two seconds apart.

**Not caused by the change in flight:** #1887 touches mail health and the relay job, nothing in
SetupHelper or `DockerSetup`. Both tests passed in #1883's CI run the same morning.

**Likely cause (unconfirmed):** `DockerSetup.TcpListen` returns `connected=false` for any exception
other than cancellation, and the tests in this class reuse fixed local ports (38443, 38080), so a
port still in use when `listener.Start()` runs would do it. The assertion does not print `error`,
so the log cannot say. Make it `Assert.That(connected, Is.True, error)` first, so the next
failure names its cause.

**FIXED 2026-10-10 (branch `flaky-tests-fixes`), cause inferred.** `TcpListen` binds synchronously before its first `await`,
so the probe never ran ahead of the listener -- that part of #1779's reading does not hold. What the
fixed ports did do: 38080 and 38443 lie in Linux's ephemeral range (32768-60999), where any outgoing
connection on a busy runner can hold them, which fits both 38443 tests failing two seconds apart while
38080 passed. Not reproduced. The tests now listen on a port the kernel picks (`TcpListen` takes a
started listener) and the assertion prints the listener's error. CI history 2026-09-05 to 10-10: 7
failures of this fixture.

---

## Any V2 fixture: `OneTimeSetUp` fails with "inotify instances has been reached"

**Where:** local only (Linux), seen 2026-10-07 on the `mail-health-severity` branch.

**Symptom:** hundreds of V2 tests fail at once (321 of 1501 in that run), every one in
`OneTimeSetUp` with `System.IO.IOException: The configured user limit (128) on the number of
inotify instances has been reached` from `PhysicalFilesWatcher`. Each `OdinHost` boot creates file
watchers, and fixtures run in parallel.

**Not caused by the change in flight:** the same build, re-run on its own minutes later, passed
1420/1420. The limit is per user, so another inotify-heavy process running at the same time
(another `dotnet test`, an IDE) can exhaust it. No other test run was visible by the time it was
checked, so the competing process was not identified.

**Cause (measured):** the desktop session itself. With no tests running, desktop processes
(plasmashell, dolphin, firefox, several `gsettings monitor`, kded6, wireplumber) already held 101
of the 128 instances, leaving ~27 for V2's parallel test hosts. Whether a run fits depends on how
many desktop apps are open at the time: the same build passed 1420/1420 once and failed
320/1501, 320/1501 and 1301/1509 on other runs that day.

**Workaround:** raise the limit (`sudo sysctl fs.inotify.max_user_instances=512`, persist it in
`/etc/sysctl.d/`), or close desktop apps. CI is unaffected.

**Seen again 2026-10-22** on `zk-keys-plan-a`: 50, then 148 of 1728 failed, every one in
`OneTimeSetUp` with the same `IOException`; 96 of the 128 instances were held before the run. The
50 from the first run passed when re-run on their own (50/50). Evidence it is not the branch: the
branch base `35031efe3` is green on `main` CI
(ubuntu sqlite and postgres, windows sqlite; runs 39692849693, 39692849925, 39692849864); and on
2026-10-23, with no tests running, the desktop already held 96 of 128 instances. Not re-run on a
clean tree (`git stash`): it passed on the same tree, so a clean run would show nothing more.

**Seen again 2026-10-24** on `zk-recovery-phrase`: 84 of 1750 failed in the full run, each in 1-6 ms
(fixture setup), across unrelated fixtures (YouAuth, plans and quota, zero knowledge); 99 of the 128
instances were held by the desktop after the run. The 84 passed when re-run on their own (84/84).

**Seen again 2026-10-26/27** on `zk-drive-api` and `zk-drive-follow-ups`: 637, then 191 of 1828, then about
30 of 1828, each failing in 1-40 ms across unrelated fixtures (peer transfers, reactions, profile, Shamir,
slugs). The error text was not captured, so inotify is likely but not confirmed. Twice another test run
overlapped: a code-review agent's, and a second V2 run of mine. Each overlapping run adds its own test
hosts' watchers. Sampled failures passed on their own (35/35), and the next full run on the same build,
alone, passed 1767/1767. The desktop held 90 of 128 instances during a run on 2026-10-27. Run one full V2
suite at a time.

**Seen again 2026-10-27** on `zk-drive-step-3`: about 40+ failures across unrelated fixtures (local tags, mail
activation, notifications), each in 5-30 ms. Other sessions' Gradle/Kotlin daemons (chat-kmp builds) were running,
and 99 of the 128 instances were held right after the run. A sample (CanGetListOfNotifications,
ItShouldRejectBadInput, CanQueryBatchByLocalTagsMatchAll) passed on its own, 7/7. Another session's build daemons
count against the same per-user limit as the desktop does.

---

## `Odin.Hosting.Tests.V2.Ported.Peer.TemporalReadTests`

- `TemporalRead_ClampsToWindow_VerifyReportsAccess_AndNormalReadIsRejected`

**Where:** CI, `windows/sqlite/debug` (seen on run 32957912470, 2026-08-26).

**Symptom:** `expected fresh file readable; got NotFound` — a peer file transfer that has not
landed by the time the assertion runs.

**Not caused by the change in flight:** the change was a mail-DNS endpoint, which this test does
not touch; the same job passes on recent `main` runs.

**Not seen in CI 2026-09-05 to 10-10** (every failed Host CI run in that window was parsed). Still
open in principle: the window is 4 s, and if the verify call plus the read take longer on a stalled
runner the fresh file falls out of it -- which would answer exactly `NotFound`. Inferred, not shown;
widening the window means sleeping longer for the old file, so it was left alone.

---

## `Odin.Hosting.Tests.V2.Ported.Peer.InboxDrainOnQueryTests`

- `QuerySmartBatch_DrainsInbox_OnRecipient`

**Where:** CI, `ubuntu/sqlite/release` (seen on run 33010865390, 2026-08-26).

**Symptom:** the test fails outright; a peer transfer has presumably not drained by the time
the assertion runs.

**Not caused by the change in flight:** the strongest evidence available — **the identical
commit failed and then passed on re-run with no code change** (`62c66902a`). Both parents of
the merge were green independently: the feature commit at 19:20 and `main` at 19:21. The
change under test touched only `Email/*`, which this test does not reach.

**Pattern worth noting:** this is the third entry from the same family — peer transfers and
timing-sensitive delivery assertions (`TemporalReadTests`, and this). If a fourth appears,
the shared cause is probably worth chasing rather than re-running.

**Not seen in CI 2026-09-05 to 10-10.** V2 hosts never start background services, so nothing races
the inline drain; the recorded failure predates the 2026-09-19 WAL harness fix, and a
`database is locked` inside `DrainIfReadyAsync` is caught and logged, leaving the query without the
file. That is the likely cause, inferred -- the failing run's server log cannot be checked.

---

## `Odin.Hosting.Tests.V2.Ported.Shamir.ShamirPasswordRecoveryTests`

- `CanEnterAndExitRecoveryMode`

**Where:** CI, `windows/sqlite/debug` (seen on run 32957912470, 2026-08-26).

**Symptom:** expects a `Redirect`, gets `Forbidden`.

**Not caused by the change in flight:** same run and reasoning as the entry above.

**Moved 2026-09-17.** Was `Odin.Hosting.Tests.OwnerApi.Shamir.ShamirPasswordRecoveryTests`; the
fixture is now ported to the fast framework and the V1 original is deleted. The recovery logic is
unchanged by the port, so if the flake is real it is still reachable -- and it is now far cheaper to
chase, because the whole fixture runs in about 2 s instead of 18 s.

**Still not reproduced, and a green local run does not clear it.** 8/8 green after the port (3 batch
runs plus 5 focused), and the V1 original also passed on the same tree -- but that was Linux/sqlite,
filtered and unloaded, whereas the recorded failure is Windows CI under parallel load. Those are not
the same experiment.

**Where to look, from reading the code rather than from a measurement:** a `Forbidden` on
`verify-enter` means an `OdinSecurityException` escaping `ShamirRecoveryService.EnterRecoveryMode`.
Two places on that path can raise one -- `HandleReleaseShardRequest` on a *player*
(`sender != requester`, or a `RecoveryEmailHash` mismatch) and the dealer-side collect. A player's
non-2xx is swallowed by the `if (response.IsSuccessStatusCode)` guard, so it would have to be raised
dealer-side. Unconfirmed: this is analysis, not a reproduction.

**Seen again 2026-09-16, 09-28 (on `main`, run 36464837400) and 10-01** -- Windows only, `Forbidden`
each time, each run taking the usual 9 s. Still undiagnosed: a security exception is logged at Warning,
which the per-test teardown does not print. Since 2026-10-10 the assertion carries the response body,
so the next failure should name the exception.

---

## `Odin.Services.Tests.JobManagement.JobManagerTests`

- `ItShouldDeleteExpiredUnsuccessfulJobsInTheBackground(Sqlite,0)`

**Where:** local, macOS, `Odin.Services.Tests` full run (2026-09-03).

**Symptom:** `Assert.That(completedJob1, Is.Null)` fails with the job still present —
`Expected: null, But was: <FailingJobTest>`. The background cleanup had not deleted the
expired job by the time the assertion ran. Only the `deleteAfterMilliseconds = 0` case fails;
the sibling case in the same theory passes.

**Not caused by the change in flight:** the change touched `VersionUpgradeService`,
`BuiltinProvisioner` and `CircleNetworkService` — logging and a phase timeout — none of which
the job manager reaches. Re-running the test alone passed (2/2), and it also passed 2/2 on a
stashed clean tree, so the failure reproduces on neither the change nor its absence.

**Pattern worth noting:** a background service racing an assertion, with a zero-length delay
as the parameter. Same family as the timing-sensitive entries above: the test asserts on work
it does not wait for.

**Seen again 2026-09-28** (local, macOS, `Odin.Services.Tests` full run, while fixing #1754). The
change touches only the link extractor and its controllers, which the job manager doesn't reach.
The test alone then passed 5/5.

**Seen again 2026-09-29** (local, Linux, full `dotnet test ./odin-core.sln`, while finishing the
identity JSON export, #1665). The change touches the export/import, the CLI and
`ScopedTransaction.DisposeAsync`, not the job manager. The machine was heavily loaded (every test
project in parallel, dev servers up). The test alone then passed 5/5.

**Seen again 2026-09-29** (local, Linux, a focused `JobManagerTests` run on the payload move branch,
which added an orphan-rescue step to the same clean-up service). Not reproduced after: 10/10 alone and
5/5 for the whole class, with the change and without it (stashed).

**FIXED 2026-10-10 (branch `flaky-tests-fixes`).** The fixed 100-200 ms sleeps in this test and its successful-jobs twin are
waits on the condition now (`WaitUntilAsync`, 5 s), naming what did not happen when they give up.

---

## `Odin.Core.Tests.Threading.KeyedAsyncLockTest`

- `LockedExecuteAsync_ConcurrentDifferentKeys_ExecutesConcurrently`

**Where:** CI, `ubuntu/postgres/release` (seen once on run 34635091541, 2026-09-11). The same
test passed on the `ubuntu/sqlite/release` and `windows/sqlite/debug` jobs of that build, and on
every other run of the branch that day.

**Symptom:** `Actions with different keys should execute concurrently.` — the
`Task.WhenAny(allTasks, Task.Delay(150))` race is won by the timeout instead of the work.

**Not caused by the change in flight:** the branch (`connection-review-support`) does not touch
`KeyedAsyncLock` or its test — `git diff main...HEAD -- '*LockedExecute*' '*AsyncLock*'` is
empty — and the test passes on recent `main` runs.

**Cause:** the test queues 50 `Task.Run` bodies that each `await Task.Delay(100)`, then asserts
they all finish inside 150 ms. That leaves 50 ms of slack for thread-pool ramp-up across 50
tasks, which a loaded CI runner can exceed. Verified by reading the test
(`tests/core/Odin.Core.Tests/Threading/KeyedAsyncLockTest.cs:316`); no fix attempted here — the
budget would need widening, or the assertion rewritten to measure concurrency rather than
wall-clock.

**FIXED 2026-10-10 (branch `flaky-tests-fixes`).** Each of the 50 tasks keeps its lock until all 50 hold theirs, which only
happens if different keys lock concurrently; no wall clock left. Verified the other way round: with
every task on one key it fails, naming "1 of 50". The sibling
`LockedExecuteAsync_MultipleTasksDifferentKeys_TasksRunConcurrently` failed the same way once in CI
(2026-09-25, 5 tasks x 50 ms, non-atomic max) and was removed as a weaker copy of this claim.

---

## `Odin.Hosting.Tests.Kestrel.ProxyProtocolListenerTests`

- `ConnectionThatSendsGarbage_IsStillLoggedAtWarning`

**Where:** CI, seen twice on the same commit (`1d79176e4`, PR #1733, 2026-09-13):
`windows/sqlite/debug` of run 34766411275 and `ubuntu/sqlite/release` of run 34766545441. The
same test passed on the other four jobs of that commit (runs 34766413714, 34766416193,
34766545403, 34766545391) — each OS/db combination both passed and failed at least once.

**Symptom:** `a peer that speaks the wrong protocol must still warn` —
`Assert.That(events, Is.Not.Empty)` after the test's 10 s wait; no Warning-level PROXY event was
captured for the connection that sent `GET / HTTP/1.1` instead of a PROXY header.

**Not caused by the change in flight:** the branch only touches
`HomebaseChannelContentService` and a new `PublicPage` test, nothing under Kestrel or the PROXY
listener; all three CI workflows passed on `main` at the branch's base (`6df4c4301`). Not
reproduced on a clean tree locally (port 8443 was occupied at the time).

Failed a third time on `21bc5fa85` (`ubuntu/sqlite/release`, run 34768975917, 2026-09-13).

**Status:** marked `[Explicit]` (2026-09-13) so it no longer runs in CI; tracked in #1734.
Remove the attribute and this entry once that is fixed.

**Cause (suspected, not reproduced):** the test disposes the socket right after writing, and
`ProxyProtocolConnectionMiddleware` links `ConnectionClosed` into the read token. If the close is
observed before the first read returns the buffered bytes, the read is cancelled with
`bytesReceived == 0` and logged at Verbose instead of Warning. Details and candidate fixes in
#1734. The test was added by `9d1315b7e` (PR #1732).

### A third method, local only, 2026-11-27

- `ResetConnection_IsNotLoggedAsWarning`

**Where:** local only (macOS, SQLite, Debug), on branch `webdrop-block-enumeration-filesync-photos-builtin-2136` and
on a clean `origin/main` (`ec8a85a38`) worktree: 3 of 3 alone on the branch, 1 of 1 on main. CI on `main` passed on the
same commit (runs 45896225965, 45896225953, 45896226041).

**Symptom:** `Assert.That(events, Is.Not.Empty)` after the 10 s wait: no PROXY event at Verbose was captured for a
socket closed with RST (`LingerOption(true, 0)`).

**Not caused by the change in flight:** it fails the same on clean main, and the branch touches nothing under Kestrel
or the PROXY listener.

**Cause, a guess not verified:** on macOS the loopback RST reaches Kestrel before or instead of the accept the
middleware logs from, so no event is written; Linux and Windows CI see it.

### A second method in the same fixture, 2026-09-17

- `HeaderFromUntrustedPeer_IsRejected`

**Where:** CI, `ubuntu/sqlite/release` on PR #1781 (run 35198…, job 105131700664). One failure in
that project's 156 tests; the fast suite in the same job was green at 1388.

**Symptom:** a different failure mode from the entry above — not a missing log event, but the
listener never came up:

```
listener on port 8445 is not accepting connections (ConnectionReset); a rejection cannot be asserted
    at ProxyProtocolListenerTests.ConnectOrFail(Int32 port, Byte[] proxyHeader):167
```

Worth noting the assertion message is a good one: it says what it could not do and why, rather
than printing a bare failure. That is why this entry can state the failure mode at all.

**CORRECTED — it IS implicated by the change in flight, and my first note here was wrong.** I
originally wrote "not caused by the change in flight" on the grounds that `git diff
origin/main...HEAD` is empty for `*Kestrel*`, `*ProxyProtocol*` and `Startup.cs`. That reasoning
only rules out a *code* path, and it is not the only causal path. PR #1781 deletes six fixtures from
this project, which changes fixture ordering — and this fixture adds its 8444/8445 listen entries
through **process-wide env vars** (`WebScaffold.RunBeforeAnyTests(envOverrides:)`), so what else is
booting around it matters.

The evidence that it is implicated:

- It **passed on PR #1776**, with identical Kestrel code, before the deletions.
- Recent `main` runs of this workflow are green.
- It then failed **twice consecutively** on #1781's `ubuntu/sqlite/release` with an identical
  message. Two-for-two is not flake-shaped.

The evidence that the defect is nonetheless pre-existing, not introduced:

- It does **not** reproduce locally: 15/15 in isolation, and the whole project green (156 tests) in
  the CI Release configuration with CI's define constants.
- The fixture pins ports 8443/8445 and never waits for the bind, which is a latent hazard
  independent of ordering.

Best reading, stated as inference rather than fact: a pre-existing fixed-port/no-bind-check defect
that this PR's reordering exposed. I could not reproduce it locally, so the mechanism is not
confirmed.

**It is not one test, and it is not a port race — second correction.** `UntrustedPeer_IsStillLoggedAtWarning`
fails identically on the postgres matrix, and those are *exactly* the two tests in this fixture that
use 8445. What the evidence actually shows:

- **Listen entry 1 (8444) comes up.** `HeaderFromUntrustedPeer_IsRejected` does a positive-control
  handshake on 8444 before touching 8445, and that control passes — so the host booted and the
  env-var listen-entry mechanism works.
- **Listen entry 2 (8445) does not.** Every test touching it fails; every test on 8443/8444 passes.
- **No bind error anywhere in the CI job log** — `address already in use`, `failed to bind`,
  `AddressInUse` and `8445` all turn up nothing from the host.

So entry 2 is *absent*, not losing a race for a taken port. That means this is **not** the
hard-coded-port hazard of #1779/#1734 that I first filed it under, despite resembling it. Tracked
separately as **#1783**.

**Status:** both 8445 tests marked `[Explicit]` (2026-09-17) pointing at #1783, so a V1
test-infrastructure problem does not block a test-migration PR. The fixture's third `[Explicit]`
test is a different issue (#1734).

**Pattern note, now narrower:** #1779's "fixed port, no happens-before" root cause still covers
`TcpProbeTests` and plausibly #1734's close-vs-read race, but not this one. Two lessons are worth
keeping: a positive control in the same test is what made "entry 1 up, entry 2 down" visible at all,
and an assertion message that says *what it could not do* ("a rejection cannot be asserted") is why
this was diagnosable from a log alone.

**FIXED 2026-10-10 (branch `flaky-tests-fixes`); all three tests run again.**

- **#1734 was a product bug, now measured.** Hammering the trusted port with 300 peers that send
  `GET /` and hang up at once: the old middleware logged 247 and 241 of them at Verbose (two runs) --
  the read was cancelled by `ConnectionClosed` before it returned the buffered bytes. Without that
  link a close completes the input after the bytes; 300 of 300 now warn.
  `ManyPeersThatSendGarbageAndHangUp_AreAllLoggedAtWarning` pins it (45 of 50 silent on the old code).
- **#1783 was a test bug -- inferred from the error code, not reproduced.** The failure was
  `ConnectionReset`, not `ConnectionRefused`: a port nobody listens on refuses, and a reset means the
  listener accepted and aborted, which is exactly what it does to an untrusted peer, on accept. On
  Linux a non-blocking connect reads `SO_ERROR` once epoll reports the socket writable, so an abort that
  lands in between surfaces as a reset from `ConnectAsync`, and `ConnectOrFail` called that "not
  accepting connections". The rejection assertion now counts a reset as the rejection. Close #1783 once
  CI runs the 8445 tests green.

---

## `Odin.Hosting.Tests.AppAPI.Transit.TransferFileTests`

- `TransientFileIsDeletedAfterSending`

**Where:** CI, `windows/sqlite/debug` (run 34908631011, attempt 1, commit `125cb622f`, PR #1739,
2026-09-14). The re-run of that job (attempt 2, same commit) passed. The same commit passed on
`ubuntu/postgres/release` (run 34908631040) and `ubuntu/sqlite/release` (run 34908630925).

**Symptom:** `Sender should no longer have the file since we used IsTransient` —
`GetFileHeader` on the sender returned something other than `NotFound` after the outbox and
inbox were processed for a transient transfer.

**Not caused by the change in flight (evidence, not proof):** the same job passed on re-run
with no code change, and the test does not appear in the logs of the 8 most recent failed
`windows/sqlite/debug` runs checked on 2026-09-14. The change (reviewed security tier) only takes
effect when a tenant enables `UseReviewedSecurityTier`, which this test does not do. Not
reproduced on a clean tree locally: port 8443 was occupied, so `Odin.Hosting.Tests` could not
start.

**Cause:** unknown. The assertion runs immediately after the transfer, so a delayed deletion of
the sender's transient copy on the slower Windows runner is a plausible explanation, but it has
not been confirmed.

**Likely resolved by the port, inferred.** 5 Windows failures 2026-09-08 to 09-15, all in the V1
fixture. The V2 port (`Ported/Transit/TransferFileTests`) drains the outbox and processes the inbox
explicitly, and it has not failed in CI since (to 2026-10-10).

---

## `Odin.Hosting.Tests.OwnerApi.Shamir.ShamirPasswordRecoveryFinalizationTests`

- `ShardingIsResetAfterPasswordIsRecovered`

**Where:** CI, `windows/sqlite/debug` only (run 35042063948, commit `fea206117`, PR #1751,
2026-09-16). The test carries `#if !DEBUG [Ignore]`, so the two Release jobs never run it — both
passed. The same Windows job passed on the two preceding commits of the same branch (`c2f6938b2`,
`26ad0ae73`).

**Symptom:** `System.TimeoutException : Failed waiting for expected state
AwaitingOwnerFinalization`, after 48 s. `SecurityApiClient.WaitForShamirStatus` polls every 100 ms
against a fixed 40 s budget; the dealer never reached that state once the four delegates had
approved their shard releases.

**Not caused by the change in flight (evidence, not proof):** `fea206117` changes exactly one file
-- `GrantOnConnectEnrollmentTests.cs` in `Odin.Hosting.Tests.V2` -- so the production code is
byte-identical to `26ad0ae73`, on which this same Windows job passed. The failing test lives in a
different assembly and never enrols a Connect circle. The 12 most recent `main`
`windows/sqlite/debug` runs (2026-09-12 to 2026-09-15) contain one failure, and it was a different,
already-registered test (`TransientFileIsDeletedAfterSending`). Not reproduced on a clean tree
locally: port 8443 is held by a local Docker container, so `Odin.Hosting.Tests` cannot start.

**Cause:** unknown. A fixed 40 s budget for a four-peer state machine on the slowest runner in the
matrix is the obvious suspect. One mechanism specific to this commit, untested: the new tests add a
third identity and peer traffic to a V2 fixture, and `dotnet test` runs test projects in parallel,
so they may have raised contention on the Windows runner without changing any behaviour. The failed
job was re-run on 2026-09-16 to see whether it reproduces.

**Pattern:** the fourth entry in the timing-sensitive peer-delivery family flagged above. Per that
note, the shared cause is now worth chasing rather than re-running.

**Seen again, 2026-10-01** (run 36830395582, commit `226bf490a`, PR #1852, `windows/sqlite/debug`
only; both Release jobs passed). The test now lives in the fast framework
(`tests/apps/Odin.Hosting.Tests.V2/Ported/Shamir/ShamirPasswordRecoveryFinalizationTests.cs`,
still `#if !DEBUG [Ignore]`) and the symptom changed shape with the port: an assertion rather than a
timeout, `Expected: AwaitingOwnerFinalization, But was: AwaitingSufficientDelegateConfirmation`,
after 9 s. Same mechanism: the dealer had not advanced past the delegates' confirmations when the
assertion ran. **Not caused by the change in flight:** `226bf490a` is the merge of `main` into the
STUN-URLs branch; the same Windows job passed 17 minutes earlier on that branch's own tip
(`bdaa69ad0`, run 36828746973), whose diff touches only the Stun config section, the socket
handshake reply and their tests, none of which the Shamir fixture exercises. The PR auto-merged on
the two green Release rows.

**Still open, 2026-10-10.** 4 Windows failures 2026-09-11 to 10-01; the sibling
`ShamirPasswordRecoveryTestForDelegates.DelegatePlayersCanApproveShardRequests` failed the same way on
`main` 2026-09-30 (run 36690679599). Read from the code: an approval is a synchronous
`accept-player-shard` call, and the player's approve only answers 200 once the dealer accepted the
shard -- so every shard reached the dealer, yet its status read stayed
`AwaitingSufficientDelegateConfirmation`, once through a 40 s poll. Inside the dealer's transaction
reads bypass the cache, so its own count is not stale. **#1909** (a cache fill that read before a write
can outlive the write's invalidation, for 2 h) would explain a status read that stays stale; that link
is a hypothesis -- no concurrent reader has been identified here.

---

## `Odin.Services.Tests.JobManagement.JobManagerTests` (second entry)

- `JobShouldHaveInternalChildDiScope(Sqlite)`

**Where:** CI, `ubuntu/postgres/release` (seen on run 35086381896, 2026-09-16, PR #1756).

**Symptom:** `AssertLogEvents` fails -- `Unexpected number of Error log events, Expected: 0, But
was: 1` -- and the test takes **30 s** rather than its usual sub-second.

**Cause (identified, unusually for this file):** the 30 s is the signature of
`BackgroundServiceManager.NotifyWorkAvailableAsync`, which polls for the target background service
`30 x 1s` and then throws `Background service 'JobRunnerBackgroundService' not found` -- that throw
is the one unexpected Error event. The test calls `StartBackgroundServices()` before
`ScheduleJobAsync`, so this is a startup race: under CI load the runner had still not registered
itself when the notify went looking, and the poll window expired.

**Not caused by the change in flight:** PR #1756 deletes tests from `Odin.Hosting.Tests` and edits
this file; it touches neither `tests/services/` nor `src/services/Odin.Services/Background/`
(`git diff main --stat` over both paths is empty), and the failing test is in a different assembly.
Ran 3/3 green locally at ~430 ms each. The two most recent `main` failures on this same workflow
(runs 34033226377 and 33409597404) were different tests, so this specific method had not been seen
failing before.

**Pattern worth noting:** same fixture as the `ItShouldDeleteExpiredUnsuccessfulJobsInTheBackground`
entry above, and the same shape -- an assertion racing a background service. Note that the 30 s poll
is only correct for a service that is *slow to start*; for one that will never start it is a
guaranteed 30 s stall plus an error. That distinction is a real defect in
`BackgroundServiceManager` (it also stalls CLI mode and pre-provisioned-cert hosts, and PR #1757
works around it in the fast test host); fixing it would likely make this flake impossible too.

**CORRECTED and FIXED 2026-10-10 (branch `flaky-tests-fixes`).** The CI log of that run (attempt 1) shows the opposite of a
startup race: the job ran and succeeded within 5 ms of being scheduled. The test saw `Succeeded` and
stopped the services; the runner was still in the tail of that job, where `JobManager.UpdateAsync`
notifies `JobRunnerBackgroundService` -- which `StopAsync` had already removed, so the notify took the
"not started yet" path: 30 s of polling, then the Error. `StopAllAsync` already made such a notify a
no-op; stopping one service did not. It does now (`BackgroundServiceManager._stopped`), pinned by
`ItShouldNotWaitToNotifyAServiceStoppedByStopAsync`, which fails on the old code. No production caller
stops a single service, so only tests reached it. The Postgres failures of `ItShouldCalculateOverdueBy`,
`ItShouldRunAChainedJobInTheBackground` and `ItShouldRunRepeatingUniqueJobInTheBackground` (33 s each,
2026-09-06/07) carry the same Error and the same fix.

---

## `Odin.Services.Tests.JobManagement.JobManagerTests` (third entry)

- `ItShouldRescheduleInTheBackground(Sqlite)`

**Where:** CI, `windows/sqlite/debug` (run 36012953591, 2026-09-24, PR #1804).

**Symptom:** the `nextRun` assertion fails with the job's original scheduled time (`But was:
1790260447308`, i.e. "now") instead of the 2100-01-01 value the `DeferJobTest` job reschedules to.
The other assertions before it (job present, state Scheduled, runCount 0) passed.

**Cause (inferred, not verified):** the test calls `StartBackgroundServices()`, schedules the job,
then `await Task.Delay(200)` and reads the job back. The 200 ms is the only synchronisation with
the background runner, so on a slow Windows runner the job had not yet been picked up and deferred
when the read happened. Same family as the two entries above: an assertion racing a background
service, with a fixed sleep standing in for a signal.

**Not caused by the change in flight:** PR #1804 moves YouAuth domain client tokens between
storage tables and touches nothing under `src/services/Odin.Services/JobManagement/` or
`Background/`; the failing test is in a different assembly. The same workflow on branch
`feed-sync-under-system-context` passed this test three times the same day (runs 36045191818,
36043697826 and two earlier), and `main`'s last run the night before was green.

**Ubuntu jobs on the same PR run were red for an unrelated reason** worth knowing when reading
that run: every failure there is Testcontainers' `OneTimeSetUp` getting
`Docker API responded with status code='InternalServerError', response='{"message":"unauthorized:
access to the requested resource is not authorized"}` when pulling images, plus the
`TearDown : NullReferenceException` that follows a failed setup. Not a test at all; the runners
could not pull from the registry. The same error hit every ubuntu run on
`feed-sync-under-system-context` that day (e.g. 36045191834). Re-run once the registry is reachable.

**FIXED 2026-10-10 (branch `flaky-tests-fixes`).** Seen again 2026-10-07 (run 37595709353). The sleep is a wait on the
deferred `nextRun` now; `ItShouldRunAndAbortInTheBackground` (2 Windows failures, 09-14 and 10-06)
and `ItShouldRescheduleOnOperationCancelledInTheBackground` (1, 10-07) had the same shape and are
fixed the same way.

## Every fixture that starts an S3 container (2026-09-24, all ubuntu CI jobs, all branches)

**Symptom:** `OneTimeSetUp: Docker.DotNet.DockerApiException : Docker API responded with status
code='InternalServerError', response='{"message":"unauthorized: access to the requested resource
is not authorized"}'` from Testcontainers' image pull, followed by `TearDown :
NullReferenceException` in the same fixtures. Around 150 failures per job; redis and ryuk pull fine.

**Cause (verified by pulling locally):** MinIO withdrew its public images. `minio/minio` left Docker
Hub on 2026-09-11 and `quay.io/minio/minio` began requiring authentication for every tag on
2026-09-24, so the pinned `quay.io/minio/minio:RELEASE.2025-05-24T17-08-30Z` returned 401.

**Fix:** the four fixtures and `docker/compose.dev.yml` now pull `rustfs/rustfs:1.0.0`, an
Apache-2.0 S3 server that speaks MinIO's API and honours its environment and command line, so the
unchanged Testcontainers `MinioBuilder` starts it. Verified locally with `RUN_S3_TESTS` defined:
`S3AwsStorageTests` (26), `S3FileStoreUnitTests` (45) and the hosting `AppNotifications`, peer and
inbox fixtures with S3 payload storage on, all green. If it recurs, check that the tag still
resolves before suspecting a test.

---

## `Odin.Hosting.Tests.V2.Ported.Peer.DeleteBatchTests`

- `DeleteFileIdBatch_WithSingleRecipient_PropagatesDeleteToRecipient`

**Where:** local, full `Odin.Hosting.Tests.V2` run (2026-09-16), 1 failure in 2 consecutive runs
of the same build.

**Symptom:** the recipient's copy has not flipped to `Deleted` by the time the assertion runs.

**Second symptom, same test (2026-09-17):** the test fails on the error-log assertion instead --
`The server logged 1 error-level event(s)`, `SQLite Error 5: 'database is locked'`, origin
`POST /api/peer/v1/host/drives/deletelinkedfile`. Same family (peer delivery racing the assertion),
different failure surface: the write contends rather than arriving late.

**Not caused by the change in flight (2026-09-17):** seen failing on the `mandatory-slugs-and-app-ids`
branch both *before* the `/simplify` cleanup (full V2 run at commit `152c0d65d`, alongside 15 other
failures that were real and since fixed) and after it, while the run in between -- the same build,
same branch -- passed 1319/1319. So it reproduces on neither the presence nor the absence of that
cleanup. The branch touches drive/circle ownership and slugs, not the peer outbox or SQLite
concurrency.

**Not caused by the change in flight:** the change was porting five unrelated `_Universal`
drive fixtures onto the fast framework; it touches neither this fixture nor the peer outbox. The
identical build passed the immediately following run, so the failure reproduces on neither the
change nor its absence.

**Pattern worth noting:** this is the fifth entry in the timing-sensitive peer-delivery family
(`TransferHistoryTests`, `InboxDrainOnQueryTests`, the Shamir entry, and this). Per the note on
those, the shared cause is worth chasing rather than re-running -- they all assert on delivery
they do not deterministically wait for. The fast framework has `Sync.DrainOutboxAsync()` /
`ProcessInboxAsync()` for exactly this; a port that keeps a V1-style implicit wait inherits the
flake.

**Second failure, 2026-09-17, and it revises the above.** The same test failed again on a full
Debug run, but *not* on the delivery assertion -- it failed in teardown, on the log-event
invariant:

```
[1/1] Error: "SQLite Error 5: 'database is locked'."
Exception origin: "POST" "/api/peer/v1/host/drives/deletelinkedfile"
```

So at least one failure in this family is not a missing wait at all: the delete never lands
because the peer's write loses a lock race, and the delivery assertion was the *symptom*. The
diagnosis above was written before `AssertLogEvents` printed events -- it was inferred from a bare
`Expected: True`, and it is now clear that a bare assertion cannot distinguish "not waited long
enough" from "the write failed". Treat the timing story as unconfirmed for this entry until a
failure is seen with a clean error log.

**This is the evidence #1777 was filed without.** When I filed #1777 I recorded that I had not
established whether SQLite write contention was reachable at realistic concurrency, as opposed to
under the deliberate hammer fixtures. This is an ordinary two-identity peer delete, on Linux, with
no hammer -- so it is reachable. Three of the entries in this file (`V1PeerReadReceiptTestsSuccess`,
`ConcurrentOverwriteEncryptedHeaderTests`, and this) are now the same `database is locked` cause.

**RESOLVED 2026-09-19 -- a harness defect, not product contention.** The V2 harness ran every test
in rollback-journal mode, not WAL. `BackupSqliteDatabase` switched the live database to
`journal_mode=DELETE` before taking the fixture's snapshot and never switched it back. The product
sets WAL once per database per process, which had already happened, so the database stayed in
rollback mode for the rest of the fixture. Measured on a live V2 host: `PRAGMA journal_mode`
reported `delete` in every test after the baseline. In that mode readers and writers block each
other and can deadlock, which WAL never does: a writer's commit waited 1051 ms behind an open reader,
against 2 ms in WAL. The reset also restored with a raw `File.Copy` over the live file. Once WAL was
back, that silently replayed the previous test's surviving `-wal` over the restored file (301 rows
seen after "resetting" to 1).

Fixed by snapshotting and restoring through SQLite's backup API, which leaves the database in WAL
and resets it correctly even with connections open. A live V2 host now reports `wal`. Results:
- 5 consecutive full `Odin.Hosting.Tests.V2` runs: all green, no `database is locked`.
- The `database is locked` toleration was removed from `V1PeerReadReceiptTestsSuccess`, and
  `PayloadConcurrentHammerEncryptedTests` is no longer `[Explicit]`. Both passed 15 of 15 local runs.

Not reproduced beforehand: the failure was roughly 1 in dozens of full runs. Also, Microsoft.Data.Sqlite
retries a busy database for 30 s before throwing, so the observed error means some request waited out
that 30 s. Rollback-mode deadlocks allow that and WAL does not; that link is inference. The product's
peer-delete path was traced and holds no transaction across I/O and never writes under an open
reader, so nothing here points at production.

---

## `Odin.Hosting.Tests.V2.Ported.DriveWrite.HammerTimeLocalUpdateBatchTests`

- `UpdateBatch_HammerTime_WithPayloads`

**Where:** local, `--filter "FullyQualifiedName~Ported.DriveWrite"` (2026-09-16), 1 failure in the
first of 8 runs of that filter on the same day.

**Almost certainly the same flake seen earlier the same day on the full suite** (PR #1768): 1 failure
in 8 full-suite runs, on the first run after a rebase, never reproduced. That one went unidentified
because the failing run's output was truncated before the test name — which is the practical argument
for the assertion rule below, and for not piping a red test run through `tail`.

**Symptom:** `Assert.That(getThumbnailResponse.IsSuccessStatusCode, Is.True)` in
`UploadAndValidatePayload` -- the thumbnail GET comes back unsuccessful. Two threads hammer
update-batch against one shared file for 100 iterations each, so a reader can hit the payload/thumbnail
of a version another thread is in the middle of replacing.

**Not caused by the change in flight:** the failure was observed on the *baseline* run, before any
edit to this fixture (the change that followed was a `/simplify` cleanup of the batch-6 DriveWrite
ports). It could not be confirmed with `git stash`: the worktree was shared with other agents at the
time, so stashing was not available. After the cleanup -- which also removed this fixture's carried
5-50 ms inter-iteration sleep -- the fixture passed 6 consecutive runs (1 full DriveWrite filter plus
5 hammer-only runs).

**Pattern worth noting:** unlike the peer-delivery family above, nothing here is waiting on a
background service; it is a genuine read-during-write race that the fixture's own two writers create,
and the original `_Universal` test has the same shape. The failure message was uninformative because
the assert was `Is.True` on `IsSuccessStatusCode`, which records no status code; the cleanup converted
this fixture's asserts to exact-status form, so a recurrence will name the code it got.

**RESOLVED 2026-09-22 (#1772), and no longer `[Ignore]`d.** The race was real and so was the 500: a
reader resolved a header, a writer replaced the payload, and the read of the file the header named
threw `OdinSystemException` from `AssertFileExists`. That now answers **404** -- the version asked for
is gone, which is a client error -- while a missing file whose version has *not* moved keeps its 500,
because there the store really has lost data. The fixture's payload and thumbnail reads accept `OK` or
`NotFound` and still reject everything else, so the claim it makes is now "never a 500", which is the
claim worth making about a race it cannot prevent. `PayloadVersionGoneTests` pins the same behaviour
deterministically by handing the read a uid that has already been replaced.

**Recurred 2026-12-11, as a 410: CI, ubuntu/sqlite/release, run 48709050070 attempt 1** (on `main`,
after #2315). `Assert.That(getPayloadToAddResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK))` got
**410 Gone** right after a successful round, and the server logged two errors during the test:
`HardDeletePayloadFile -> source payload does not exist [...-test_key_1-117765675610800129.payload]` and the
same for its 200x200 thumbnail. A 410 means the header the read resolved, read again, still named a payload
whose file was missing: not the 404 race above, but a header naming a deleted payload.

*Verified by reading the code:* the error is logged only by a delete of a payload that is already gone.
After a successful update-batch, `UpdateBatchAsync` deletes the payloads the update replaced, which it works
out from the header it read before copying (`existingHeader`). The write itself is conditional only on the
*caller's* version tag (`UPDATE ... WHERE hdrVersionTag = @tag`), and `UpdateBatchAsync`, unlike
`DeletePayload`, `UpdatePayloads` and the batch writes, never checked that the header it read was at that
tag (`AssertVersionTagMatches`, "a write that rebuilds a header it read must call it", #2093). With a stale
header read, a caller holding the current tag wins the write, and the update is built on the stale header:
its replaced payload, which the writer that replaced it had already deleted, is deleted again (the logged
error), the current payload is orphaned, and any other payload the stale header names is written back into
the file though it was deleted (data loss: every read of it answers 410).

*Verified by running:* `StaleHeaderWriteTests.AnUpdateBatchOverAStaleHeaderBuildsOnTheCurrentOneAndKeepsTheEditSinceIt`
plants the stale cached header (`ServeStaleHeaderRowAsync`) and updates with the current tag. Before the
fix the update answered 200 and the header it wrote named the second payload's replaced, deleted uid (the
server also logged "File metadata ... missing these payloads"). After the fix it passes, and so does the
whole V2 project locally (2,494 passed, 60 skipped; run before the read-side change below).

*Fixed:* every write that rebuilds the header it read now reads it through one helper,
`ReadHeaderAtVersionAsync`. The writers are update-batch, the metadata-only and full overwrites, payload
delete, payload upload, the versioned hard delete and the batch writes. The helper reads the header again
past the cache when the cached read is not at the caller's tag, and refuses with 4160 (`VersionTagMismatch`)
if it is still not. A write behind the file's current version gets the 4160 it got before, now before
anything is copied or deleted. A write at the current version is built on that version, where before it
was built on the stale header (overwrites, update-batch) or refused with a false 4160 (payload delete,
payload upload, hard delete, batch writes). `StaleHeaderWriteTests` covers the update-batch, both
overwrites and the payload delete. Before the fix, the metadata overwrite named the deleted payload, and
the full overwrite deleted it a second time and orphaned the current one.

*The read side, fixed too:* a stale cached header (#2093, #2241) also explains the 410 itself. Both the
reader's header and the second look in `AssertPayloadVersionHasNotMovedAsync` came from the cache, so a stale
entry naming a replaced, deleted payload was answered 410 ("gone for good"). The stored header had moved on,
so the right answer was the 404 for a replaced version. When the file is missing, the second look now reads
the stored header past the cache, without a transaction. A 410 is answered only if the stored header still names the payload. If
it doesn't, the drive's cached entries are dropped, as a write to the drive drops them, so a stale copy goes
under every key it sits under (file id, unique id, global transit id) and the next read gets the current header. Payload and
thumbnail reads share that path. Nothing else on the read paths changes. *Verified by running:*
`PayloadVersionGoneTests.AStaleCachedHeaderNamingAReplacedPayloadAnswersReplacedNotGone` serves a stale cached
header after a replace. Before the fix, the V1 and V2 payload and thumbnail GETs all answered 410. After it,
they answer 404, and the read after each one gets the current version.
`AStaleCachedHeaderIsDroppedUnderIdsTheFileNoLongerHas` checks that a stale copy under a unique id and a global
transit id the file no longer has is dropped too.

*Not reproduced, and still not established:* where the stale cache entry comes from (#2093, #2241). 13,200
rounds locally (11 runs at 600 iterations x 2 threads, with temporary logging of every successful
update-batch built on a header behind the caller's tag, and in 5 of the runs of every cached read that lagged
the caller's tag while the database did not) saw neither. The V2 host is SQLite with an in-memory cache only
(`OdinHost`, no Redis), as in CI. With both halves fixed, a stale entry can no longer be written into the
file or answered as a 410. The first reader through it gets a 404, which the test accepts, and drops it. The test's
payload and thumbnail asserts now print the version they read and its payload uid.

## `Odin.Hosting.Tests.V2.Ported.Connections` — the introduction family

- `Introductions.IntroductionTestsAutoAcceptEnabledOnAllIdentities.WillHandleWhenAllWhenConnectionsFailsVerification`
- `Introductions.ConfirmConnectionTests.CanConfirmConnection`
- `Introductions.AutoAcceptTests.WillNotAutoAcceptWhenRecipientDisablesIntroductions`

**Where:** local, full fast suite (1231 cases) under `ParallelScope.Fixtures`, 2026-09-16/17.
3 distinct failures across ~20 full-suite runs; each fixture passes in isolation and on most runs.

**Symptom:** an assertion that a connection exists, not a log-event failure. e.g.
`sam.dotyou.cloud must hold merry.dotyou.cloud as an introduced connection / Expected: True, But was: False`,
and `ConnectionStatus / Expected: Connected, But was: None`. The introduction simply never landed.

**Cause -- corrected 2026-09-17, the first diagnosis was wrong.**

The original entry blamed the test framework: `DrainAsync` makes `DefaultDrainRetryPasses = 3` passes
where V1's running background service retried up to `OutboxOperationMaxAttempts = 30`, so an item
needing more than three was said to be abandoned here and delivered there.

That is not what happens. `DrainAsync` calls `BringForwardScheduledItemsAsync()` between passes
(`PeerOutboxProcessorBackgroundService.cs:134`), which pulls a deferred item's `nextRun` forward and
retries it. The retry budget is not the constraint. **The introduction send genuinely fails, several
times in a row, under concurrency** -- the test is reporting a real defect, not a framework shortfall.

Do not "fix" this by draining harder. Tracked as a product issue: **#1778**.

Worth knowing the production asymmetry while reading these failures: a failed `ConnectIntroducee`
item used to reschedule for a flat **+10 minutes**. Tests bring that forward; production waits it
out. Fixed for #1778: both introduction workers now use the outbox's calculated backoff
(`OutboxWorkerBase.CalculateBackoffNextRunTime`, 10 s steps then 30 s steps), and the retry path
logs the `OdinClientErrorCode` at Warning so the transient failure is named in production logs.

**Update 2026-09-25 -- not reproduced since the WAL harness fix.** 8 consecutive full
`Odin.Hosting.Tests.V2` runs on `main` (1360 passed each, none failed) with a temporary trace on
every `ConnectIntroducee` failure path: the trace never fired, so no introducee send failed at all.
`7d8bcbdd5` (2026-09-19, two days after this entry) found the V2 harness had been running SQLite in
rollback-journal mode, where readers and writers block each other ("database is locked", #1777).
That is the likely transient failure here, but it is **inferred, not confirmed**: no captured
failure of these three fixtures names it. If one goes red again, the Warning above says why.

**Update 2026-09-28 -- a mechanism that produces this exact symptom, reproduced and fixed.** One failed
`establishconnection` callback on an auto-accept left the accepter `Connected` and the requester `None`,
with nothing to retry it. Reproduced by `IntroductionPeerFaultTests` (the fault injected with
`Host.PeerFaults`) and fixed in #1825. **Inferred, not confirmed:** that this is what failed in the three
fixtures above -- no captured run of them names the callback.
**Update 2026-09-26 -- the 2026-09-25 fix covered only one failure path.** The backoff above applied
only when the send failed with an `OdinClientException`. A network, timeout or other failure left
the worker as `OdinOutboxProcessingException`. The processor then rescheduled it for "now" and
logged it at Error, so `HandleRecoverableTransferStatus` never ran. Measured with a throwaway probe
against an identity no host serves: all 30 attempts went in ~350 ms, with 32 Error lines, and then
the item was dropped. #1752 then routed the worker through `SendHandledAsync`, which
stopped the fast loop but classes such a failure as `UnknownServerError` and drops it on the
**first** attempt, logged only at Debug -- the PR's tests, run against `main` on 2026-09-28, showed
exactly that. `ConnectIntroduceeOutboxWorker` now retries every failure on the backoff and logs a
Warning when it gives up, which `Isolation/ConnectIntroduceeRetryTests` pins. Whether that path is what reddened these three
fixtures is still **not confirmed**. It would explain "the introduction simply never landed" (a
brief failure burning every attempt at once), but no captured failure names it.

**Not caused by the log-event invariant** that was enabled in the same change: these are assertion
failures about connection state, independent of log assertions. The invariant is what made them
visible, by prompting the repeated full-suite runs that surfaced them.

## `Odin.Hosting.Tests.V2.Ported.Transit` — error-log events cross fixture boundaries

- `Transit.TransitBadCATDetectionTests.CanDetectBadCAT_and_UpdateICR_and_FallbackToPublicAccess`
- any fixture in `Ported/Transit` that does **not** list issue #1771's message in
  `ToleratedErrorLogSubstrings`

**Where:** local, `--filter "FullyQualifiedName~Ported.Transit"` under `ParallelScope.Fixtures`,
2026-09-17, while porting the `AppAPI/Transit` batch. Roughly 1 failing run in 3 of that filter
before the ported fixtures were given the toleration; the failing test differed run to run.

**Symptom:** a log-event failure, never an assertion failure — `The server logged N error-level
event(s) during this test`, every one of them
`Remote identity host failed: Referenced filed and metadata payload encryption do not match`
with origin `POST /api/peer/v1/host/drives/upload` (issue #1771).

**Cause — measured, not inferred: a fixture's log store receives Error events produced by another
fixture's host.** The tests that fail this way make no peer call at all. The clean experiment:
running `Ported.Transit.AppTransitQueryTestsForPublicFiles` (Merry and Pippin are not even connected
in it; nothing is uploaded over transit) together with `TransitCommentFileRoutingTests` (a known
#1771 producer) and nothing else reddens the *former* with the latter's error text — 1 failing run in
5. The same fixture alone passed 6 consecutive runs, and 6 more as part of the four ported
`AppTransit*` fixtures. So the per-host log isolation asserted in `V2Fixture.AssertNoErrorLogEvents`'
own remarks ("each `OdinHost` owns its own store, and the sink is bound to that host's store at
startup") does not hold under `ParallelScope.Fixtures`. Peer *routing* is not the culprit:
`TestServerHolder` is registered per host, not statically. The likely mechanism is Serilog's static
`Log.Logger`, which `UseSerilog` replaces on each host boot, but that was not confirmed.

**Worked around, not fixed.** The five fixtures ported in this batch list the #1771 substring in
`ToleratedErrorLogSubstrings` with a comment; `Ported.Transit` then passed 6 consecutive runs.
`TransitBadCATDetectionTests` does not carry that toleration and is still exposed — it was left
untouched because it belongs to an earlier batch and was not part of this one. Note that the
toleration is what makes the *bleed* survivable; while it is in place, a fixture that tolerates the
message cannot distinguish its own occurrence of #1771 from a neighbour's. Fixing the isolation
(or #1771) is what removes the whole class.

**RESOLVED 2026-09-26 -- both halves.** #1775 (2026-09-17) fixed the isolation: each host keeps its
own Serilog sink. #1771 removed the error itself. The recipient refused a comment whose encryption
disagrees with its referenced file (S2040) with `OdinRemoteIdentityException`, which the middleware
turns into a 503. The sender's outbox treats a 503 as recoverable, so it retried a transfer that
could never succeed, and the recipient logged an Error on every attempt. The refusal is now a 400,
which is not logged at Error. Before that change, on `main`, only the two deliberate S2100 rows of
`TransitCommentFileRoutingTests` produced the message (4 events each: the initial attempt plus
three drain retries), and 5 of 5 runs of `Ported.Transit` were green. The last toleration of the
message is gone.

---

## `Odin.Hosting.Tests.V2.Ported.DriveWrite.ConcurrentOverwriteEncryptedHeaderTests`

- `Overwrite_Encrypted_PayloadManyTimes_Concurrently_MultipleThreads`

**Where:** CI, `windows/sqlite/debug` only (run 35184385873, 2026-09-17). Failed after 2m14s.
`ubuntu/sqlite/release` and `ubuntu/postgres/release` passed the same commit; 1 failure in 1367.

**Symptom:** `Assert.That(tag.HasValue, Is.True) / Expected: True, But was: False`, three times in one
`Assert.Multiple`. The fixture runs 20 threads x 50 iterations, each overwriting its own encrypted
header and carrying the version tag forward; a null tag means an upload did not succeed.

**The assertion did not say why, and that is now fixed.** `UploadAndValidateHeader` captured the
status code (it counts 500s into `_serverErrorCount`) and then returned a bare `null`, so the failure
printed `Expected: True` and nothing else. It now returns the status alongside the tag and asserts on
the status, so the next occurrence names the code. This is the third time in one sitting that a
precomputed-bool assertion hid a diagnosis -- see also #1772 (a 500 behind `IsSuccessStatusCode`) and
the log-event invariant (three product bugs behind `Expected: 0`).

**CORRECTED 2026-09-17 -- it is not #1777, and the first guess here was wrong.** The paragraph that
stood here attributed this to the SQLite busy-timeout contention of #1777, reasoning from the
`[Explicit]` sibling `PayloadConcurrentHammerEncryptedTests`, whose comment names exactly that. The
improved assertion then produced the actual evidence and it does not support that: the uploads
answer **`InternalServerError`** on six named iterations, and the failing run's log contains **no**
`database is locked` anywhere in the `Odin.Hosting.Tests.V2` section. Reasoning from a neighbour's
comment is not evidence. Now tracked on its own as **#1780**.

What the evidence does say: each thread overwrites *its own* file, so this is twenty concurrent
writers against one **drive**, not several writers racing one file. The server-side exception behind
the 500 did not reach the CI output, so the cause is still unknown; the fixture now captures the
first 500's response body into the assertion message so the next run names it.

**Frequency: roughly two failures in three Windows runs — it is intermittent, not deterministic.**
It passed the full 20x50 run on `windows/sqlite/debug` for PR #1781 (job 105144168218) after failing
on two earlier commits. So a green Windows run does not clear it, and the response-body capture added
for diagnosis has not fired yet — the cause still rests on the six
`Expected: OK, But was: InternalServerError` iterations from the failing runs.

**Status: left RUNNING on `windows/sqlite/debug`, on purpose (decision 2026-09-17).** It was
briefly `[Ignore]`d against #1780; that was reverted. Unlike its two siblings
(`PayloadConcurrentHammerEncryptedTests`, then `[Explicit]` -- running again since the 2026-09-19
journal-mode fix, see the `DeleteBatchTests` entry -- and `UpdateBatch_HammerTime_WithPayloads`,
which ran again once #1772 landed on 2026-09-22), this one stays in CI. The failure is a real product defect rather than a
timing artefact, and ignoring it would buy a green board at the price of the signal. #1780 is marked
high priority. **Do not "fix" this by ignoring or weakening the assertion** -- the claim it makes,
that a losing writer is refused cleanly rather than blowing up, is the only coverage of that claim
in the suite. The fixture captures the first 500's response body into the assertion message, so each
red run should name the exception behind it.

**Not confirmed pre-existing.** The port carries the `_Universal` original's concurrency shape
unchanged and the `[Explicit]` sibling's comment predates this work, which argues it is not new --
but I could not run Windows locally, and both Linux matrices pass, so `main` has not been checked.

**New symptom, 2026-09-25 -- the log-event invariant, not a 500.** PR #1807 commit `ca4c3702d`,
run 36131064361, `windows/sqlite/debug` only (both Linux jobs on the same commit passed). The
uploads did not fail; the per-test teardown did, on one error-level server log event:
`HardDeletePayloadFile -> source payload does not exist [...\files\7\4\<fileId>-pknt0001-<uid>.payload]`.
Not caused by the PR: its diff is circle enable/disable and touches no drive, payload or upload
code, and the next commit (`edcb0b130`, no drive changes either) passed all three jobs. Inferred,
not traced: a writer cleaning up a payload version another writer had already replaced -- the same
concurrent-writers-on-one-drive shape as #1780, surfacing as a missing file rather than a 500.

**Same symptom on Linux, 2026-09-29.** PR #1833 commit `65ffe4044`, run 36566548856,
`ubuntu/sqlite/release` (S3 payloads): two `HardDeletePayloadFile -> source payload does not exist`
events in the teardown, 1 failure in 1472. So it is not Windows-only. Not caused by the PR: its drive
changes add `IDriveFileStore.OpenReadAsync` and a check on the payload *read* path when a payload is
missing; nothing on the overwrite or hard-delete path that logs this (`LongTermStorageManager.cs:210`)
changed.

**CORRECTION 2026-10-10: the `HardDeletePayloadFile` failures are a different fixture.**
`PayloadConcurrentHammerEncryptedTests` has a method of the same name,
`Overwrite_Encrypted_PayloadManyTimes_Concurrently_MultipleThreads`, and that is what failed on
2026-09-25, 09-29 and the seven Ubuntu runs since: its output reads "Threads 9, Iterations 100" and the
missing file carries its payload key `pknt0001`, while this fixture runs 20 x 50 and uploads no payload
at all. See the new `PayloadConcurrentHammerEncryptedTests` entry. This fixture's own symptom, the 500
of #1780, has not been seen in CI since 2026-09-17 -- two days before the WAL harness fix; whether that
fix is why is not established.

**Seen on Linux too, 2026-10-16 (locally, Ubuntu, Release).** Branch `slim-socket-notifications`
(no upload, payload or overwrite changes). Failed twice in full `Odin.Hosting.Tests.V2` runs that
overlapped with a Release rebuild and WebScaffold socket tests on the same machine; passed 3 of 3
runs on its own straight after. Only the failure line was captured: two fixtures share this test name
(this one and `PayloadConcurrentHammerEncryptedTests`), so which failed, and with which symptom, is unknown.

---

## `Odin.SetupHelper.Tests.TcpProbeTests`

- `ItShouldConnectToHttpPortAndGetExpectedResponse`

**Where:** CI, `ubuntu/sqlite/release` on PR #1776 (run 35187682935, 2026-09-17), 1 failure in a
project of 11 tests. `Assert.That(connected, Is.True) / Expected: True, But was: False`.

**Not caused by the change in flight, and this one is easy to be sure of:** `git diff
origin/main...HEAD` is *empty* for `tests/apps/Odin.SetupHelper.Tests/` and for `TcpProbe` /
`DockerSetup`. The PR is a test migration in `Odin.Hosting.Tests.V2`; it cannot reach a TCP probe
in another project. Stated precisely: the recent `main` runs of this workflow are all green, so I
am *not* claiming this has been observed on `main` -- only that the PR does not touch the code
involved.

**Confirmed flaky on the identical commit:** re-running only the failed job, with no code change,
passed. That is the strongest available evidence -- the same build both failed and passed.

**Does not reproduce locally:** 12 consecutive runs of the fixture, all green, on an idle machine.
That fits a race that needs a loaded runner to lose.

**The race, read from the source** (`TcpProbeTests.cs:26-33`):

```csharp
var listenTask = DockerSetup.TcpListen(38080, cts.Token);   // not awaited to "bound"
var (success, message) = await tcpProbe.ProbeAsync("127.0.0.1", "38080");
await cts.CancelAsync();
var (connected, error) = await listenTask;
```

Nothing synchronises the probe with the listener actually being bound and accepting. On a loaded
runner the probe can run before the listener is ready, or the cancel can arrive before the accept
completes, and `connected` comes back false. Two further hazards in the same shape: the port
**38080 is hard-coded**, so two jobs or fixtures on one runner collide; and the assertion is on a
precomputed bool, so the failure prints `Expected: True` and never says which of the two happened.

**Tracked as #1779. Fix, not done there** (out of scope for a test-migration PR): have `TcpListen` expose a
"listening" signal to await before probing, take an ephemeral port instead of 38080, and assert on
`error` before `connected` so the message survives. Note the file already carries a retry for
external flakiness (`843ab7f64`, #1328), so this area has a history.

**FIXED 2026-10-10 (branch `flaky-tests-fixes`)** -- see the first `TcpProbeTests` entry above. Kernel-picked ports, and the
assertion prints `error`.

## `Odin.Services.Tests.LinkMetaExtractor.LinkMetaExtractorTests` — the live-website tests

- `TestFacebookUrl` (and, by the same mechanism, every test in this file that calls `ExtractAsync`
  on a real URL: Twitter/X, Instagram, LinkedIn, Google Meet, GitHub, ...)

**Where:** local only, mostly. Most sit under `#if !CI_GITHUB`, so CI never compiles them; `TestHtmlUrl`
did not, and ran in CI too. Seen 2026-09-28 while fixing #1754. **All `[Explicit]` since 2026-10-26**
(see the top of this file).

**Symptom:** `NullReferenceException` at `ogp.Title` -- `ExtractAsync` returned null because the
page fetch itself failed. Once in six runs; the other five fetched the page.

**Not caused by the change in flight:** a null `ogp` means the page fetch failed, and #1754 touches
only the controllers' status and the image step, which runs after a successful page fetch and can
null `ImageUrl` but never the whole result. The one failure was the first run of the session; the
next five reached the image step. **Cause, inferred:** the test depends on a third-party site
answering an anonymous crawler, and nothing retries or isolates that.

**Separately, a real change in what this test sees (not flakiness):** Facebook's `og:image` URL
(`lookaside.fbsbx.com/lookaside/crawler/media/...`) answers this crawler with `text/html`. Before
#1754 that HTML went out as `data:text/html;base64,...` and `ClassicAssert.NotNull(ogp.ImageUrl)`
passed on it. #1754 rejects it, so the assertion is now "no image, or a real png/jpeg/gif".

---

## `Odin.Hosting.Tests.V2.Ported.DriveWrite.PayloadConcurrentHammerEncryptedTests`

- `Overwrite_Encrypted_PayloadManyTimes_Concurrently_MultipleThreads`

**Where:** CI, Ubuntu (sqlite and postgres) and Windows, 9 failures 2026-09-25 to 10-08 across
unrelated branches (e.g. runs 36131064361, 36566548856, 37839445685). Not reproduced locally: 10 of 10
runs green on an idle machine. Previously filed under `ConcurrentOverwriteEncryptedHeaderTests` by
mistake (same method name).

**Symptom:** the per-test teardown finds `HardDeletePayloadFile -> source payload does not exist`
(`LongTermStorageManager.cs:210`), for a `pknt0001` payload.

**Why it should not happen, read from the code:** each of the 9 threads replaces the payload of its own
file, one request after another, so the payload `UpdatePayloads` deletes -- the one the header it just
read references -- should still exist.

**Candidate cause, a hypothesis:** **#1909**. If the header read came from a cache entry two versions
old, the request would delete the payload its predecessor already deleted (this Error) and leak the
real previous one. #1909 shows deterministically that such a stale entry can survive an invalidation;
it does not show that a concurrent reader of this file exists. Leave the test running: the Error is the
only signal.

**Again 2026-10-16.** PR #1970 (`slim-socket-notifications`) commit `e7dd4e369`, run 38875476846,
`ubuntu/sqlite/release`: one `HardDeletePayloadFile -> source payload does not exist` event for a
`pknt0001` payload, the only failure in the run; postgres and Windows passed on the same commit. Not
caused by the PR: it changes socket notifications and no upload, payload or overwrite code.

**Again 2026-10-18, after the #1909 fix.** PR #1977 (`soft-delete-batch`) commit `665f5db16`, run
39121528552, `ubuntu/postgres/release`: the same single `pknt0001` event ("Threads 9, Iterations 100"),
the only failure in the run; `ubuntu/sqlite/release` and `windows/sqlite/debug` passed on the same
commit. The branch contains #1973 (the stale-cache-fill fix, merged 2026-10-17), so a stale fill of the
kind #1909 describes is no longer a sufficient explanation: either the cause is elsewhere, or a path the
remove count does not guard is involved. Not caused by the PR: it adds soft-delete-batch and peer
permission checks and changes no upload, payload or overwrite code.

**Again 2026-10-20.** PR #1989 (`plan-endpoint`) commit `850eda8c1`, run 39500115635,
`ubuntu/sqlite/release`: the same single `HardDeletePayloadFile -> source payload does not exist` event
for a `pknt0001` payload, the only failure in 1710; postgres and Windows passed on the same commit. Not
caused by the PR: it adds `GET /api/v2/plan` and a recipient-out-of-storage transfer status, and changes
no overwrite or hard-delete code.

**Again 2026-11-05, and locally for the first time.** Branch `selective-share-shares` (PR 3) on top of
`a988cae62`, a full V2 run on a busy machine (V1 and services ran right after): the same single
`HardDeletePayloadFile -> source payload does not exist` event for a `pknt0001` payload ("Threads 9,
Iterations 100"), the only failure in 1979. 5 of 5 reruns of the test alone were green. Not caused by the
branch's change in that round: it serves drive public keys to any identity and moves a peer-write record
into `ServerMetadata`, and an owner overwrite passes no record and takes the same path as before.
The next full local run on the branch, under heavier load (V2 took 10 minutes instead of 6), failed the
same way once more. CI passed the branch's commits that day on all three platforms (runs 41997783602,
41997783776, 41997783347 for `861076d08`), and main's recent CI runs are green. Not run on a clean `main`
tree locally.

**Again 2026-11-07 and 11-08.** PR #2077 (`server-share-sealed-arrivals`) commit `9f285e8ea`, run
42364376538 attempt 1, `ubuntu/sqlite/release`; PR #2088 (`peer-send-results-on-socket`) commit
`2ba22df6c`, run 42466134155 attempt 1, `ubuntu/postgres/release`; PR #2089 (`feed-update-sender-check`)
commit `b44785b76`, run 42487081735 attempt 1, `ubuntu/postgres/release`. The same `source payload does
not exist` events; all three passed on a rerun.

**Cause found and fixed 2026-11-08 (verified).** FusionCache dates a tag remove when the remove starts,
and stores that date over whatever the tag had when it gets there. When two removes of one drive's tag
overlap, the slower one can store the earlier date last, and every entry stored after that date is live
again, though the later remove expired it. A trace of the cache during the hammer (temporary logging,
removed) caught it: one remove took its date and stored it 70 ms later, after four other removes on the
drive; the tag's date went back 70 ms, and a file header stored in between was served at a version the
database had already replaced. `UpdatePayloads` then deleted the payload that stale header listed (the
previous request had already deleted it: the Error) and left the real previous payload behind. The
remove count from #1909 cannot see this: the entry was stored with no remove in flight. The same code is
in FusionCache v2.9.0, the latest release.

- `FusionCacheWrapper` now runs one remove of a tag at a time on a node, so each stores a later date than
  the one before (`TagRemoveOrderTests` stalls a remove between its date and its store, and fails
  without this).
- `UpdatePayloads` refuses with `VersionTagMismatch` when the header it read is not at the caller's
  version tag, instead of replacing the payloads of whatever version it read.
- The test now requires every overwrite to succeed: each thread only changes its own file, so a refusal
  is a stale read, and it no longer passes as a quiet `400`.

Not covered: across nodes sharing Redis, two nodes' removes of one tag still race the same way in L2
(and their clocks differ).

---

## `Odin.Hosting.Tests.Cli.IdentityKeyMaterialTests`

- `TheExportRefusesACertificateKeyItCannotRead`

**Where:** CI, Windows, 2026-10-07 and 10-08 (runs 37616111370, 37768076321).

**Symptom:** `Expected: IdentityExportRefusedException, But was: null`.

**Cause -- verified, a product bug, FIXED 2026-10-10 (branch `flaky-tests-fixes`).** The export decided it could read a
certificate key by decrypting it (AES-CBC). Under a wrong storage key about one decryption in 256 still
ends in valid PKCS7 padding, and the garbage decodes as a string, so the export carried it as the key.
Each run makes a new certificate, so each run had that 1-in-256 chance. The export now checks the key
fits its certificate, as the import already did. `TheExportRefusesAWrongKeyWhoseDecryptionHappensToLookValid`
searches for such a key and fails on the old code with the CI message.

---

## `Odin.Core.Tests.Util.TryRetryTests`

- `Execute_Void_WithRandomDelay_AppliesDelayInRange`

**Where:** CI, `ubuntu/postgres/release`, once (2026-10-01, run 36868772437).

**Symptom:** the retry took longer than `maxDelay + 50 ms`. **Changed 2026-10-10 (branch `flaky-tests-fixes`):** the wall-clock
upper bound is gone. `RandomDelay_StaysInRange` asserts the range on `CalculateDelay` itself, and the
wall-clock test keeps only the lower bound (Thread.Sleep guarantees a floor, not a ceiling).

---

## `Odin.Hosting.Tests.AdminApi.AdminApiRestrictedAttributeTest` -- a tenant service notifies the job runner before it starts

- `PingShouldReturn401IfWrongApiKey` (any V1 fixture can be the one that catches it)

**Where:** CI, `windows/sqlite/debug`, 2026-10-01 (run 36868760644); the test took 55 s.

**Cause -- verified from the log, a product bug, filed as #1910.** Startup starts every tenant's
background services in `LoadRegistrations` before the system services, `JobRunnerBackgroundService`
among them. frodo's `SecurityHealthCheckBackgroundScheduler` (5 s delay in Debug, 65 s in Release)
scheduled its job while tenants were still migrating; the notify polled 30 s for the job runner, threw,
and the scheduler exited with an unhandled exception -- the Error the teardown counted. Not fixed here:
the fix is a startup-order decision.

---

## `Odin.Hosting.Tests._Universal.TenantStatus.TenantStatusTests`

- `TransferToPausedRecipientWaitsInSenderOutboxAndArrivesAfterResume`

**Where:** CI, `ubuntu/postgres/release`, once (2026-10-06, run 37425156109).

**Symptom:** after the resume and a drain, the item stayed in the sender's outbox, not checked out,
for the full 90 s (`Total Items: 1 Checked Out 0`) -- i.e. it was deferred again rather than delivered,
which fits the recipient still answering 503 after the admin call returned. The fixture teardown also
counted one Error event, but the V1 assertion printed only the count. **Undiagnosed.** Since 2026-10-10
the V1 and services log-event assertions list the events in their message, so a recurrence will say more.

**Fixture teardown, 2026-10-21:** `TearDown failed for test fixture ... TenantStatusTests`, "Unexpected
number of Error log events", Expected 0 but was 1, on `ubuntu/sqlite/release` (run 39618216754, PR #1991,
whose change is in the upload path only). The event is `Could not align background services of
20000000-...-0002 with its status (attempt 1); retrying ...: "simulated failure to align background
services"`. `AFailedAlignmentAfterAnotherNodesChangeIsRetried` throws that failure on purpose, and
`FileSystemIdentityRegistry` logs it at Error before retrying. The fixture asserts log events only once,
at `RunAfterAnyTests`, and the test does not declare the Error it causes. `main` passed
`ubuntu/sqlite/release` on b9b076985 the same day, so the event usually doesn't reach the count. Why it
only sometimes does is **undiagnosed**. It may also be the unexplained Error in the 10-06 failure above.

**Again 2026-10-26, twice:** `windows/sqlite/debug` on PR #2013 (run 40318120453) and
`ubuntu/postgres/release` on `main` right after #2013 merged (run 40320676997), the same event both
times. #2013's other jobs passed on the same code, and it touches no registry or tenant-status code:
three occurrences in five days, on three OS/db combinations, so it is no longer rare.

**Again 2026-11-13 and 2026-11-19, same event:** `windows/sqlite/debug` on PR #2137 (run 43432544297; its two
ubuntu jobs passed on the same commit) and `ubuntu/sqlite/release` on PR #2132 (run 44550549070; its postgres and
windows jobs passed). Neither PR touches the registry or tenant status. Fixing it probably means the test declaring
the Error it causes, rather than more evidence.
Once more on PR #2132's next commit, `ubuntu/postgres/release` (run 44560460181), the same event.

**Fixture teardown: fixed 2026-11-19 (PR #2132).** It was never random at the source: run alone,
`AFailedAlignmentAfterAnotherNodesChangeIsRetried` failed the fixture's teardown 3 of 3 times on this event. The test
now asserts the Error was logged, and the fixture's teardown ignores only that event (an `InvalidOperationException`
with the simulated message). Why the full CI suite usually didn't count it remains unexplained. The
`TransferToPausedRecipientWaitsInSenderOutboxAndArrivesAfterResume` outbox failure above is separate and still open.

---

## `Odin.Core.Storage.Tests.Cache.CrossNodeStaleFillTests`

- `AFillOnOneNodeThatLoadedBeforeAnotherNodesRemoveDoesNotOutliveIt(False)`

**Where:** CI, `ubuntu/sqlite/release`, PR #1996 (`feed-acl-before-queue`) commit `28ef8ce0e`, run 39984085175,
2026-10-23. `ubuntu/postgres/release` and `windows/sqlite/debug` passed on the same commit, and the `(True)` case
of the same test passed right after it in the same job.

**Symptom:** not the test body but its `[TearDown]`: `StopNodes` (`CrossNodeStaleFillTests.cs:44`) disposes each
node's service provider, and StackExchange.Redis throws while closing the connection:
`NullReferenceException at StackExchange.Redis.ConnectionMultiplexer.AllComplete(Task[] tasks)
(ConnectionMultiplexer.cs:553)`, from `CloseAsync` / `DisposeAsync`.

**Not caused by the PR:** #1996 changes unencrypted feed distribution only (`FeedDriveDistributionRouter`,
`SendUnencryptedFeedFileOutboxWorkerAsync`, a feed ACL test); nothing in the cache, Redis, or this fixture.

**Cause, confirmed 2026-11-25 (#2069):** a double dispose of the node's Redis connection, a product bug, not the
test's. FusionCache's `RedisBackplane` disposes the multiplexer it is handed when it unsubscribes, on a thread-pool
thread (`RedisBackplane.Disconnect`, `RedisBackplane.cs:88` in FusionCache 2.1.0), while the container disposes the
same `IConnectionMultiplexer` singleton; the two closes race inside StackExchange.Redis. Seen with a proxy counting the
multiplexer's closes: `Dispose` from the backplane plus `DisposeAsync` from the container. That proxy can't see a close
made through `IDatabase.Multiplexer` (the real multiplexer), so whether `RedisCache` (the L2) ever closes it, on a
force-reconnect say, is not known; it didn't in this test. Production wires Redis the same way, so it closed the
connection twice at shutdown there too.

**Fixed** by the PR for #2069: the backplane gets the shared connection through
`BorrowedConnectionMultiplexer.Lend` (`FusionCacheWrapperExtensions.AddCoreCacheServices`), which passes every call on
except the close and dispose ones, so the container closes it once. `SharedRedisConnectionDisposeTests` checks that, and
fails without the fix (two closes). Both classes then passed 12 of 12 runs in a row locally. Remove this entry if CI
stays green on it for a few weeks.

**Again 2026-11-03:** `ubuntu/postgres/release` on PR #2059 (`selective-share-shares`) commit `b3e13951b`, run
41618641608, the same `TearDown` NullReferenceException. `ubuntu/sqlite/release` and `windows/sqlite/debug` passed on
the same commit, which changes circles and drive shares, nothing in the cache, Redis or this fixture. The failed job
was re-run.

**Again 2026-11-05:** `ubuntu/sqlite/release` on PR #2056 (`selective-share-circle-keys`) commit `5f250abd6`, run
42092307328, the same `TearDown` NullReferenceException; the re-run passed. Filed as #2069, with a hypothesis: the
multiplexer is disposed twice, once by FusionCache's Redis L2/backplane and once by the container.

## `Odin.Hosting.Tests.V2.ZeroKnowledge.SelectiveShareTests`

- `ASharesWritesReachTheOwnersDevicesAndItsMember`

**Where:** CI, `ubuntu/postgres/release` on `main`, commit `104b80a8b` (the #2074 merge), run 42180919649, 2026-11-06.
`ubuntu/sqlite/release` and `windows/sqlite/debug` passed on the same commit, and the re-run of the failed job passed.

**Symptom:** after the share write, Frodo's device socket got its FileModified, but Sam's member socket saw no event at
all within 10 s (`KeptSocket.WaitForAsync`, `SelectiveShareTests.Events.cs:331`, from line 152).

**Not caused by the commit:** #2074 adds the key-header transform; it changes nothing in shares, share events or
sockets (inferred from its diff).

**Cause, a hypothesis:** the member's event is dropped, not late: the publish side reads the member's share rows before
the new row is visible to it, or the test socket's registration races the first event. Filed as #2076.

**Cause, verified by reading code:** `DriveShareService.WriteSharesAsync` published the events inside its transaction's
`using`, so before the COMMIT (`ScopedConnectionFactory`: `Commit()` only marks it; the COMMIT runs on dispose). #2076
reproduced the dropped event on a two-node PostgreSQL set. Fixed by publishing through `tx.AddPostCommitAction`; after the
fix the test passed 10 of 10 runs alone and the whole fixture passed, locally on SQLite only (2026-12-08). Not yet rerun
on PostgreSQL, and the socket-registration race named above isn't ruled out by this.

**Seen again:** locally, 2026-11-07, branch `member-writes-by-gtid`, once in a full `SelectiveShareTests` run (10 s, the
same symptom), which changes the share rows a member's socket event carries (all of theirs, not the lowest only). It
passed alone, and the whole fixture passed 3 of 3 runs after. Not run on a clean tree for this sighting; the evidence
that it predates the branch is the `main` CI failure above. The test's member is in one circle, so the change gives it
the same single row as before (inferred from the diff).

**Seen again:** CI, `ubuntu/postgres/release`, PR #2224 (`peer-staged-metadata-writes`, commit `34d68ccc8`), run
46178752744, 2026-11-28: the same symptom ("Sam: the file, with his share: no FileModified matched; seen:" empty, 10 s).
`windows/sqlite/debug` passed the same commit, and `AdminControllerTest` + `SelectiveShareTests` passed 3 of 3 locally
on that branch (SQLite). #2224 changes only direct-write peer transfers; this test's share write is the owner's own.

**Seen again:** locally, 2026-11-29, branch `same-ms-commit-wait` (#2234's fix), once in a full V2 run on SQLite (10 s, the
same symptom). It passed 5 of 5 runs alone right after. The branch adds a wait of about 1 ms after each identity
transaction takes its write lock; whether that makes the race more likely is not known.

**Seen again:** CI, `ubuntu/postgres/release`, PR #2247 (`write-chunk-64k`, commit `58600723f`), run 46705779550,
2026-12-01: the same symptom ("Sam: the file, with his share: no FileModified matched; seen:" empty, 10 s, from line 152).
`ubuntu/sqlite/release` and `windows/sqlite/debug` passed the same commit. #2247 changes only how a payload stream is
copied to disk; the share write and its socket events don't go through that copy (inferred from the diff).

## `Odin.Hosting.Tests._Universal.AppNotifications.ConnectionChangeNotificationTests`

- `Disconnect_PushesConnectionChanged`

**Where:** CI, `ubuntu/sqlite/release`, PR #1626 (`add-v2-followers-controller`) commit `bf0ca80ed`, run
40947890910, 2026-10-29. `ubuntu/postgres/release` (run 40947891126) and `windows/sqlite/debug` (run 40947890992)
passed it on the same commit.

**Symptom:** `OperationCanceledException: Aborted`, inner `ObjectDisposedException` on
`System.Net.WebSockets.WebSocket`, from `TestOwnerWebSocketListener.StartReceiving` awaited by its
`DisconnectAsync`: the receive loop was still reading when the test's listener closed the socket.

**Not caused by the PR:** #1626 adds the v2 follower controller and its tests; it changes nothing in
connections, notifications, WebSockets or this V1 fixture. Recent `main` runs were not checked.

**Cause, a hypothesis:** the listener's teardown disposes the socket under its own pending `ReceiveAsync`, and the
resulting abort escapes `DisconnectAsync` instead of being treated as the expected end of the stream.

---

## `Odin.Hosting.Tests.V2.Auth.V2CookieSocketTests.PreAuth_IgnoresABody_AndAnOwnerCookieBesideTheBearer`

**Fixed 2026-11-06, on branch `v2-routes-js-lib-gaps`, before reaching `main`.** It compared the `Set-Cookie` header with the
raw token, but the cookie's value is URL-encoded, so it failed whenever the random token held a `+` or a `/`. That is most
runs: it failed 4 in a row here, after passing two full runs. It now compares with the encoded token, and passed 6 in a row.

---

## `Odin.Hosting.Tests._V2.Tests.Peer.V2PeerAppNotificationWebSocketTests`

- `APeerTokenEndsWithTheConnectionItWasMintedUnder`

**Where:** CI, `ubuntu/sqlite/release`, PR #2132 (`context-cache-key-per-token-type`), run 44550549070,
2026-11-19. `ubuntu/postgres/release` and `windows/sqlite/debug` passed it on the same commit; it passed 8 of 8
runs locally (macOS, sqlite) on the branch.

**Symptom:** the old-connection token was refused, but by a TCP reset during the handshake read
(`WebSocketException: The remote party closed the WebSocket connection without completing the close handshake`,
`Connection reset by peer`) instead of the expected error frame. `Assert.ThrowsAsync<Exception>` matches that exact
type only, so it failed the test.

**Cause (from reading the code, branch `peer-socket-refusal-frame`):** with no device context yet, the peer dispatcher
started the socket's close before it sent the unencrypted error frame, so the close could reach the client first,
or the frame's send could fail on the closing socket and abort it (the reset).

**Fix:** the server now waits for the authenticationError to go out, then closes with PolicyViolation. The test's
`Assert.CatchAsync<Exception>` tolerance is gone: it asserts the frame and the close code
(`ConnectRefusedAsync`, `AssertTokenRefused`). A reset here again is a regression, not this flake. One known way
left to a NormalClosure instead of the refusal: a client notification broadcast to the socket in the window before
its close (the broadcast removes sockets with no context; not changed by that branch).

---

## Seen once, not chased (2026-09-05 to 10-20)

- `TransitCommentFileRoutingTests.FailsWhenSenderCannotWriteCommentOnRecipientServer` --
  `NullReferenceException`, `main`, 2026-09-15 (run 34917362703), ubuntu/sqlite. Before #1771 changed
  that refusal to a 400; not seen since.
- `SignatureCheckTest.ItShouldDownloadCertificate` (PushNotification) -- downloads from the internet;
  Windows, 2026-09-17. `[Explicit]` since 2026-10-26.
- `ConnectionChangeNotificationTests` (3 tests) and `OwnerAppSettingsTests.CanGetAndReadOwnerAppSetting`
  -- `OneTimeSetUp` could not resolve `*.dotyou.cloud` (2026-09-11, 09-13): runner DNS, not a test.
- `DnsProbeTests` -- failed on every run while the live DNS records they assert on were changing
  (2026-10-01), fixed by #1858 and b195cf613. Broken, not flaky; a test that asserts on live DNS will
  do it again. Again 2026-10-26, Windows only (run 40318120453, PR #2013):
  `ItShouldResolveARecordDomainToIpWithCache` got an empty address after its three retries, while
  `homebase.id` still resolved to the expected 75.2.60.5 from elsewhere and the Linux jobs on the same
  commit passed: the runner's DNS. **All five `[Explicit]` since 2026-10-26.**
- Two Windows runs stopped after about an hour with no failing test in the log (36480736192,
  36573203843): a hang, test unknown.
- Ten Odin.Hosting.Tests.V2 tests in one local full run on macOS, 2026-10-17, branch `plan-quota`:
  `AppDeletesItsOwnCircleAndRemovesItsMembers`, `ConnectionAlreadyFullyProvisioned_IsNoOp`,
  `ConnectionMissingWriteOnlyKeyPair_IsBackfilled`, both `ConnectionRequiringKskUpgrade_*`,
  `CreateNewApp_WithAuthorizedCircles_AfterSamIsConnected_Multiple_Circles`,
  `AppExtData_CoreUpdate_PreservesBulkPayload`, `ReviewedConnection_CanSeeConnectedContent`,
  `AdoptingWithoutBothSlugsIsRefused("   ","drive")`, `AppQueryBatchEnforcesPermissionsOnAnonymousDrive`.
  The run took over 10 minutes against the usual 3.5, so the machine was loaded. All 15 cases passed when
  re-run alone, and the next full run on the same tree was clean (1607 passed). Load, not the change.
- `V2PeerAppNotificationWebSocketTests.MemberReceivesFileAddedOverV2PeerWebSocket` (both cases) -- Windows
  `windows/sqlite/debug`, branch `plan-quota`, 2026-10-20 (run 39378352064, attempt 1). `(null)` failed with
  `OperationCanceledException: Aborted` over a disposed `WebSocket`; `(Minimal)` then failed its handshake with
  `Unauthorized to read to drive`. Passed on re-running the job (attempt 2) with no change, and passes on the
  ubuntu jobs of the same commit and on recent `main` Windows runs. The branch touches nothing in peer
  WebSockets (hosting plans and quota checks). Undiagnosed. Seen again locally on Linux, 2026-11-07, on an
  earlier version of branch `sealed-change-after-conversion`: `(Minimal)` timed out waiting for the fileAdded event
  (30 s) in a full V1 run that shared the machine with the V2 and unit suites. It passed in the branch's two earlier
  full V1 runs that day, and 3 of 3 runs of the class alone on the same tree. The `main` CI runs of 2026-11-06 and
  2026-11-07 passed on all three jobs (ubuntu sqlite and postgres, windows; e.g. run 42337240572), which run this project
  (I: not checked in their logs). Not run on a clean tree locally.
  **Again 2026-12-11, `ubuntu/sqlite/release`** (run 48709050070, attempt 2), the same pair as in October: `(null)`
  threw `OperationCanceledException: Aborted` with an inner `ObjectDisposedException` from
  `ManagedWebSocket.ThrowIfInvalidState`, out of the listener's receive loop through `DisconnectAsync`, after the
  notification had arrived (358 ms, so not the 30 s wait); `(Minimal)` then got `Unauthorized to read to drive`.
  **Diagnosed and fixed 2026-12-11, branch `flaky-peer-socket`: two test bugs, no product bug.**
  1. `DisconnectAsync` (in `PeerTestAppWebSocketListener`, and the same code in `TestOwnerWebSocketListener`) cancels
     its own receive and caught only `TaskCanceledException`. `ManagedWebSocket.ReceiveAsyncPrivate` (.NET 10 source)
     registers `Abort()` on the token, enters its receive lock, then calls `ThrowIfDisposed()`; a cancel that lands
     between the two finds the socket already aborted, and the catch turns the `ObjectDisposedException` into a plain
     `OperationCanceledException("Aborted")`, which is not a `TaskCanceledException`. Reproduced outside the repo on
     .NET 10.0.15 (a loopback Kestrel socket, one thread cancelling as another enters `ReceiveAsync`): 1 in 80,000
     runs gave exactly that exception and inner frame, every other run a `TaskCanceledException`. The client
     aborted its own socket, not the server: a server close arrives as a close frame or a
     `WebSocketException(ConnectionClosedPrematurely)`. Fix: `DisconnectAsync` catches `OperationCanceledException`
     and disposes the socket in a `finally`.
  2. The test called `Shutdown` (which disconnects the two identities) after `DisconnectAsync`, outside a `finally`,
     so the throw left Frodo and Sam connected. The next case's `PrepareScenario` creates a new drive and a new circle
     granting it, but the host's connection request to an identity it is validly connected to is refused
     (`CannotSendConnectionRequestToValidConnection`, `CircleNetworkRequestService.SendConnectionRequestAsync`), and
     the accept then finds no pending request; neither result was checked. The member stays in the first case's
     circle only, so the peer read context (`CircleNetworkService.TryCreatePeerSubscriberReadContextAsync`, built
     from the connection's circle grants) has no read on the new drive, and the handshake refusal is correct. Not a
     stale cache (#1909): the circle that would grant the drive was never granted. Fix: the test disconnects in a
     `finally`, like the rest of the class, and `PrepareScenarioWithCircle` asserts that the request and the accept
     succeeded, printing the status and body, so a leftover connection fails there by name.
  Verified by reading the code and the .NET source, and by the reproduction above; the CI log has no server line for
  the refused request (I: the log level hides it). The V1 project could not be run on the machine where this was
  fixed (its ports were taken), so the fix is not yet run against this test. The 2026-11-07 local `(Minimal)` timeout
  is a different symptom and stays unexplained.
- Four `_Universal` tests that call the admin API fail locally on macOS with `HttpRequestException: nodename
  nor servname provided, or not known (admin.dotyou.cloud:4444)`: `AnUnsentOutboxItemsFileIsAmongTheQueuedFiles`,
  `ItemIsDroppedOnceItHasBeenDeferredForLongerThanTheMaxAge`, `PausedSenderDoesNotSendFromItsOutbox` and
  `TransferToPausedRecipientWaitsInSenderOutboxAndArrivesAfterResume`. Seen 2026-10-21 on branch
  `feed-acl-before-queue`; they fail the same way with the branch's `src` changes stashed. Environment:
  `WebScaffold` sets `Admin__Domain=admin.dotyou.cloud`, and that name does not resolve on this machine
  (presumably it needs a hosts entry, as the identity domains have). Not a product failure.
  **Also in CI, 2026-11-19:** `ItemIsDroppedOnceItHasBeenDeferredForLongerThanTheMaxAge` on `ubuntu/postgres/release`,
  PR #2132, run 44560460181: `Name or service not known (admin.dotyou.cloud:4444)`. The same job's other admin-API tests
  (`AnUnsentOutboxItemsFileIsAmongTheQueuedFiles` before it, `PausedSenderDoesNotSendFromItsOutbox` and
  `TransferToPausedRecipientWaitsInSenderOutboxAndArrivesAfterResume` after it) passed, and the sqlite and windows jobs
  passed it on the same commit. No hosts entry is involved: `admin.dotyou.cloud` resolves to 127.0.0.1 in public DNS
  (`ns1.id.pub`, checked 2026-11-19), so this was a transient lookup failure on the runner (I).
- `V1TagTests.CanQueryModifiedByLocalTagsMatchAtLeastOne(Owner,OK)` (Odin.Hosting.Tests.V2) -- `ubuntu/sqlite/release`,
  branch `feed-acl-before-queue`, 2026-10-21 (run 39672278932): the owner's `QueryModified` with
  `LocalTagsMatchAtLeastOne` returned no file carrying the tag just set (`Expected: True But was: False`, line 489).
  The `App` and `Guest` cases of the same test passed in that job, the `postgres/release` and `windows/sqlite/debug`
  jobs of the same commit passed, and all three cases pass locally on the branch. The branch only changes feed
  distribution for channel drives, which this test does not touch. Undiagnosed.
  **Again 2026-11-27, locally (macOS, SQLite, Release):** the `(App[Write],OK)` case, in a full `Odin.Hosting.Tests.V2`
  run on branch `uninstall-optional-builtin-apps-2138` (#2138), which changes app uninstall and built-in provisioning,
  not tags or queries. All three cases passed when rerun alone straight after, and the previous full run on the
  branch passed it. Undiagnosed.
  **And again** in the next full run on the same branch: `(App[Write],OK)` and `(Guest[Read],OK)`. The whole
  `V1TagTests` class (23 tests) then passed three times in a row alone. The test queries `QueryModified` with no
  `MinDate`, straight after setting the tags, so a timing window is the likelier cause than the branch (I: not traced).
  **Clean tree:** on `origin/main` `ec8a85a38` (the branch's base) in a separate worktree, `V1TagTests` passed 5 of 5
  runs alone. The four failed `main` CI runs since 2026-11-23 (45809837040, 45703175142, 45569517207, 45245045988)
  each failed only `ASharesWritesReachTheOwnersDevicesAndItsMember`, not this test. So it is not shown failing on main;
  it has failed only in full local runs on this branch, which changes nothing it touches (V: the branch diff has no
  query, tag or local-metadata code).
- Four Odin.Hosting.Tests.V2 tests in one filtered local run (136 tests: app uninstall, app registration, owner
  console, chat-app migrations), macOS, SQLite, Debug, 2026-12-05, branch `preinstalled-builtin-apps` (#2251) with the
  change refusing to revoke a core app: `AppRegistrationTests.RegisterNewAppWithCorsHostNameAndPort`,
  `V10ToV11ChatAppMigrationTests.V11_IsIdempotent`, `V11ToV12ChatAppMigrationTests.V12_IsIdempotent` and
  `YouAuthErrorRedirectTests.YouAuth060_ADomainClientWithAKeyOnAnotherCurveIsSentBackWithAnError`. The run took
  33 minutes with a load average of 37 from other worktrees' runs; the error messages were not kept. All four passed
  alone straight after, and so did their three classes whole (36 tests). None of them revokes a core app through the
  changed path (V: the two migration tests that do, `V11_SkipsRevokedChatApp_AndPreservesRevocation` and `V12_…`, use the internal
  `MarkRevokedAsync` and passed in both runs). The `main` CI runs of 2026-12-04 and 2026-12-05 (47326686845,
  47494383074 and their sibling jobs) passed on all three jobs (I: those runs not checked for these tests by name). Not
  run on a clean tree, so not confirmed as pre-existing; load, most likely (I).

---

## `Odin.Services.Tests.PublicPage.HomebaseSsrServiceTests.MarkdownCaption_ShowsAsEncodedPlainTextWithLineBreaks`

**Where:** local only, seen once (macOS, SQLite, Debug, 2026-11-24), with the machine under heavy load from a
full `Odin.Hosting.Tests.V2` run in another worktree.

**Symptom:** the caption came back with its Markdown unstripped:
`<h1># **Hi** &lt;script&gt;x&lt;/script&gt;<br/>- two</h1>` where the test expects `<h1>Hi …<br/>two</h1>`, so
`MarkdownText.ToPlain` returned its input as it was.

**Evidence it is not the change in flight** (branch `ssr-encode-interpolated-values`, which doesn't touch
`MarkdownText`): it passed straight after, alone and twice in the full `FullyQualifiedName~PublicPage` set (102 tests)
on the same tree, and on a clean tree (`git stash`).

**Cause:** unknown. A guess, not verified: `MarkdownText` or the Markdown library initialises something shared lazily,
and a parallel test saw it half-made.

**Seen again:** 2026-12-22, macOS, Debug, `MarkdownTextTests.ToPlain("__bold__ and _italic_", …)`: the input came back as
it was, after 164 ms, on `origin/main`'s source, while `Odin.Hosting.Tests.V2` ran beside it. It passed on the next run.
Likely (not verified): `MarkdownText.Convert` returns its input when a regex passes its 100 ms match timeout, which a
loaded machine can cause.

---

## `Odin.Hosting.Tests.V2.Ported.Feed.AppAcceptedConnectionFeedSyncTests.AppAcceptedConnection_BackPopulatesTheFeedWithTheNewContactsSecuredPosts`

**Where:** CI, `ubuntu/postgres/release`, PR #2258 commit `ca7d8377c`, run 47325426254, 2026-12-04. The
`sqlite/release` and `windows/sqlite/debug` jobs of the same commit passed it.

**Symptom:** after the app's accept, the sync job and Sam's inbox drain, Sam's feed held one post, not two
(`Assert.That(feedSearchResults.Count, Is.EqualTo(2))`, `FeedScenario.cs` line 160): the secured post, which goes
through the inbox, was missing.

**Evidence it is not the change in flight:** the PR changes how long an owner session lasts and which rows count as
one; Sam's session was fresh and valid throughout. The `postgres/release` job passed it on the branch's next CI run
(`8d21902d4`, run 47487840836), and the seven runs of that workflow on `main` before it passed.

**Cause:** unknown. A guess, not verified: on Postgres the inbox drain ran before the job's deposit was visible to it.

---

## `Odin.Hosting.Tests.V2.DriveWrite.SoftDeleteHeaderReadTests.RenamesRacingASoftDeleteBatchEndAtTheTombstones`

**Where:** CI, `windows/sqlite/debug`, PR #2320 commit `f352ba802`, run 48836481673 attempt 1, 2026-12-11. The ubuntu
jobs of the same commit passed it.

**Symptom:** a `NullReferenceException` at `delete.Content!.Results`, line 127, after 2 m 16 s. The assert just before it
checked `IsSuccessStatusCode` and passed. Refit 8 sets that from the HTTP status alone, so the soft-delete batch was
answered with a success status but no body the client could read. The endpoint never returns null, and the server
logged no error event (the fixture's teardown checks for them even when a test has failed).

**Evidence it is not the change in flight:** the PR changes how writes and payload reads get a header, not the
soft-delete batch or how a response is written. The test passed 3 runs of 30 rounds in a row locally on the PR's branch
(Linux, Debug). None of the 4 earlier failed runs of the Windows workflow, back to 2026-12-09, failed on it.

**Cause:** unknown. The assert now checks `IsSuccessful` and prints the status and Refit's error, so the next failure
says what the client could not read.

---

## `Odin.Hosting.Tests.V2.Notifications.SharedAppSocketTests.ACommandNamingAnAddedApp_RunsAsThatApp`

**Fixed 2026-12-19, on branch `fix-shared-socket-flaky`.**

**Where:** CI, `windows/sqlite/debug` only: runs 48771631407 (`data-upgrade-levels`, 2026-12-11), 49113381314
(`model-names-in-comments`, 12-13), 49577363710 (`main`, 12-15), 50395586637 (`optional-runs-at-owner-login`, 12-18)
and 50399642704 (`main`, 12-18). The ubuntu jobs of the same commits passed it.

**Symptom:** `the receipt was processed by the command run as the drive's app`: the transfer history had no
`ReadByRecipientTimestamp` (line 306).

**Cause:** the arrival of Sam's receipt reaches the socket code through the pub/sub queue, after Frodo's inbox has it,
so it can be handled after the test added the drive's app to the socket. The drain on arrival
(`AppNotificationDispatcher.TryDrainInboxForDriveAsync`) then ran as that app and took the receipt. The test's own
command found the inbox empty, and the history was read before that drain had written the receipt. Confirmed by
delaying the command 300 ms on a local build: the old test failed with the CI message.

**Fix:** the socket's own app now reads the drive, so the socket hears the arrival. That notice goes out after the drain
on arrival has run, and the test waits for it before adding the drive's app. It also asserts that nothing processed
the receipt on arrival. With the same delay the test passed; without it the class passed 3 runs in a row.

## `Odin.Hosting.Tests.V2.Peer.RefusedPeerSendTests.APeerUpdateToTwoRecipientsReachesBoth`

**Where:** CI, `windows/sqlite/debug`, PR #2384 commit `9988a365d`, run 51379433597, 2026-12-23; the ubuntu
sqlite job of the same commit passed it. Locally it fails every time when run alone (15 of 15 on the PR branch, 3 of
3 on a clean `main` at `a71d29a19`), and passes when run with the rest of `RefusedPeerSendTests` (3 of 3 on that
`main`) and in the full V2 run.

**Symptom:** teardown fails on one error-level log event: `Failed to clean up transient file …; record is already
marked complete`, with `OdinSystemException: HardDeleteFileHeaderAsync() unable to delete header`. The test's own
assertions (both recipients have the update) pass.

**Not caused by the change in flight:** #2384 touches only the bulk circle add; the failure reproduces on a clean
`main`.

**Cause, not confirmed:** the test sends a peer update to Frodo and Sam, one outbox item each on one transient file,
and fails Sam's first try. `PeerOutboxProcessorBackgroundService.CleanupIfTransientItem` marks an item complete, then
hard-deletes the transient file once `PeerOutbox.HasAnyItemForFileAsync` finds no item left. If both items finish
close together, both may find none and both delete, and the second finds no header. Logging when each item marks
complete and checks would confirm it.
