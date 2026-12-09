# Submission

## The five defects

1. **Unsafe cache.** `SimpleObjectCache` used a plain `Dictionary` shared as a singleton by every request and the sweeper, so concurrent writes could corrupt it; it is now a `ConcurrentDictionary`, which makes each cache operation atomic without changing the interface.

2. **Check-then-act race in reserve.** `TryReserveAsync` read the stock, checked it and decremented it as separate steps on a shared object, so concurrent callers all passed the check and oversold (a thread-safe cache does not protect the objects inside it); the whole read-check-decrement-insert now runs under one `SemaphoreSlim` gate, which makes it atomic.

3. **Local vs UTC time in expiry.** `IsExpired` compared the UTC `ExpiresAt` against local `DateTime.Now`, so reservations expired early or late on any non-UTC server; stamping and checking expiry now both use one injected `TimeProvider`, so the two sides cannot disagree.

4. **Sweeper could not be stopped.** The sweeper was a fire-and-forget `while (true)` loop that blocked a thread with `Thread.Sleep` and `.GetResult()`, never read its token and had a no-op `StopAsync`; it is now a `BackgroundService` on a `PeriodicTimer` that passes the host's `stoppingToken` into the sweep, so shutdown cancels it cleanly.

5. **`200 OK` on insufficient stock.** `CreateReservation` returned `Ok(...)` with an error body when stock ran out, which clients read as success; it now returns `409 Conflict`, as the spec requires.

## Other findings

- **Status changes were never written back.** Confirm, release and expiry changed `reservation.Status` in place and relied on the cache handing out live references; with any store that returns copies, a confirmed sale would later be expired and its stock sold again. Every status change now calls `_reservations.UpdateAsync`, and a test with a copy-returning cache fails without the fix.
- **`[Required]` does nothing on a `Guid`.** An omitted `productId` arrived as `Guid.Empty` and produced a `404` instead of a `400`; the controller now rejects it with `ValidationProblem()`.
- **The service trusted its callers.** A non-positive quantity would *add* stock and a non-positive TTL would create an already-expired reservation, because only the HTTP DTO checked them; the service now throws `ArgumentOutOfRangeException` for both.
- **`Status` was serialised as a number.** The spec says it is a string; `JsonStringEnumConverter` is now registered in `Startup`, and I found this by calling the running API over HTTP.
- **Live entities were returned to callers.** Responses were the cached objects themselves, so they could change while being serialised; the service now returns immutable `ProductResponse`/`ReservationResponse` records.

## Design notes

- **One global gate.** Confirm, release, sweep and every read take the same gate once, on entry, and share one `SettleLockedAsync`, so stock comes back exactly once however they interleave. The trade-off is no parallelism across products; per-product locks are the upgrade path. The gate lives on `InventoryService`, so the service must stay a singleton (noted in `Startup`).
- **Expiry is settled on read and by the sweeper.** Reads settle lapsed reservations first, so a `GET` after expiry is always correct without waiting up to 1 second for the sweeper; the sweeper keeps state current for reservations nobody reads. The trade-off is an O(n) scan per call; a `PriorityQueue` ordered by `ExpiresAt` makes it O(due) if needed.
- **Cancellation.** Every action passes its request token through to the gate wait, and only there: once the gate is held the operation finishes, so a cancelled request can never leave stock taken with no reservation.
- **Errors.** Every error response is RFC 9110 `ProblemDetails`, the same shape the framework uses for its own `400`s and `404`s.
- **Tests.** A `ManualClock` drives every expiry test, so they are deterministic and never sleep. Added tests cover lifecycle and races, cancellation, sweeper shutdown, the JSON contract and the HTTP status of each controller result.
