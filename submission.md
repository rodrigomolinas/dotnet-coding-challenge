# Submission

## 1. Unsafe cache

`SimpleObjectCache` was backed by a plain `Dictionary` that is shared as a singleton across all requests and the background sweeper, so concurrent writes could corrupt it (lost entries, exceptions, hangs); I replaced it with `ConcurrentDictionary` (keeping `UpdateAsync` a no-op for missing keys), which makes every cache operation atomic without changing the interface.

## 2. TOCTOU race in reserve

`TryReserveAsync` read the shared `Product`, checked `Stock < quantity`, then decremented it as separate steps, so concurrent callers could all pass the check and oversell or lose decrements (a thread-safe cache doesn't protect the mutable objects inside it); I wrapped the whole read-check-decrement-insert in a single `SemaphoreSlim` gate (not `lock`, since it awaits inside), making it atomic and exact, at the cost of serialising all products behind one lock, which is acceptable for an in-memory store and can be upgraded to per-product locks or a conditional-update database if throughput matters.

## 3. `DateTime.Now` vs `UtcNow` in expiry

`IsExpired` compared the UTC-based `ExpiresAt` against local `DateTime.Now`, so on any non-UTC server reservations expire early (east of UTC) or linger past their TTL (west of UTC), which breaks rule 2; I changed it to `DateTime.UtcNow` so both sides of the comparison use the same clock, and added `ExpiryTests`, which fails on any non-UTC machine without the fix (I deliberately skipped injecting `TimeProvider` to keep the diff small).

## 4. Sweeper lifecycle: `Thread.Sleep`, ignored token, no-op `StopAsync`

`ReservationExpirySweeper` ran a fire-and-forget `while (true)` that pinned a thread-pool thread with `Thread.Sleep`, blocked on `SweepExpiredAsync().GetAwaiter().GetResult()`, never read its token, and had a no-op `StopAsync`, so it could not be stopped and could be killed mid-sweep on shutdown (the `StartAsync` token only covers startup, so merely honouring it would not have helped); I rewrote it as a `BackgroundService` using `PeriodicTimer` and `await`, passing the host's `stoppingToken` through a new `CancellationToken` parameter on `SweepExpiredAsync` so shutdown cancels an in-flight sweep and the loop exits, keeping a per-sweep catch so one failure doesn't stop the host, and added `SweeperLifecycleTests` to prove `StopAsync` cancels the sweep and ends the loop.

## 5. Wrong HTTP status on insufficient stock

`CreateReservation` mapped `ReserveResult.InsufficientStock` to `Ok(...)`, so a failed reservation came back as `200 OK` with an error body, which clients and retry/monitoring tooling read as success and which contradicts the spec's `409 Conflict` (and the `Conflict` already used for illegal state in `Confirm`); I changed it to `Conflict(...)` and added `ReservationsControllerTests` pinning both the 409 and the 201 success path.

## Additional finding: `[Required]` is a no-op on `Guid`

`CreateReservationRequest.ProductId` is a non-nullable `Guid`, so `[Required]` never fires and an omitted `productId` arrives as `Guid.Empty`, producing a misleading `404` instead of the `400` the spec requires for a body that fails validation; I added an explicit `Guid.Empty` check in `CreateReservation` returning `400` (server-assigned ids are never `Guid.Empty`, so it can never be valid), choosing this over `Guid?` + `[Required]` to avoid touching the model and Swagger schema, at the cost of validation living in the action rather than declaratively, with a test in `ReservationsControllerTests`.

## Implemented functionality: confirm, release, expiry

`ConfirmAsync`, `ReleaseAsync` and `SweepExpiredAsync` all take the same global `SemaphoreSlim` once, at their entry point, via `using var _ = await AcquireAsync()` (the gate isn't reentrant, so the private `*Locked` helpers assume the caller holds it and never take it themselves), and all three go through one `SettleLockedAsync` that moves an `Active`, lapsed reservation to `Expired` and returns its stock only if it is still `Active`, so whichever of sweep, release or confirm gets there first returns the stock exactly once; expiry is also settled lazily on `GetProductAsync`, `GetReservationAsync` and `TryReserveAsync` so clients never observe stale state or a spurious 409 while waiting for the 1-second sweeper tick, at the cost of an O(n) scan per call (noted in a `ponytail:` comment) and, as with the gate itself, no parallelism across products.

Design note: the lazy settle and the sweeper deliberately overlap. Lazy settle on access provides correctness (a read after expiry is always right, which a 1-second timer cannot guarantee), while the sweeper keeps the stored state converged for reservations nobody reads, as the spec's "happens automatically" asks; it does not make the lazy scan cheaper, so if reservation counts grow the scaling path is a `PriorityQueue` ordered by `ExpiresAt`, making settle O(due) instead of O(n).

## Additional finding: `Reservation.Status` serialised as a number

The spec defines `Status` as a string (`Active|Confirmed|Released|Expired`) but the default System.Text.Json behaviour emitted the enum as `0..3`, which unit tests that call controllers directly cannot see; I registered `JsonStringEnumConverter` on the MVC JSON options in `Startup` (rather than annotating the entity, to keep serialisation out of the data project) and added `JsonContractTests`, which serialises with the real app's options, after finding it by exercising the running API over HTTP.

## Cancellation

Only the sweeper carried a `CancellationToken`, so an aborted HTTP request kept waiting for the gate and then did its work for nobody; every `IInventoryService` method and controller action now accepts a token (ASP.NET binds `RequestAborted` automatically) and passes it to `SemaphoreSlim.WaitAsync`, deliberately honouring it only while waiting for the gate and never after acquiring it, so a cancelled request can never leave state half-applied (stock taken but no reservation), with the sweep also allowed to stop between reservations since each settle is atomic; the token is not passed to the in-memory cache, whose operations complete synchronously, and `CancellationTests` cover pre-cancelled calls, controller propagation and cancelling a waiter while another request holds the gate.

## Response DTOs

The API returned the live cache entities, so a serialiser could read a `Product` or `Reservation` while another request mutated it under the gate, and callers could mutate shared state; `IInventoryService` now returns immutable `ProductResponse` / `ReservationResponse` records built under the gate (before the entity is published, for `CreateProductAsync`), with the same field names and the existing `ReservationStatus` enum so the JSON contract and the provided tests are unchanged, at the cost of a small `From(entity)` mapping per type (no mapping library for two types), and covered by `DtoSnapshotTests` (a returned snapshot does not change when state later does) and contract tests pinning the exact JSON fields.
