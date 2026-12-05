# Catalogue activation implementation (Member B)

## Existing integrated contracts

A supplies Service/StaffService.Activate/Deactivate, persisted flags, access checks
and staff mutation behavior. C supplies the employee transaction lock and booking
coordination checks. D supplies trusted actors, serialized conversations, bound
callbacks and retry routing. Activation uses these existing implementations.
No entity, mapping, migration, booking or shared transport changes are required.

BookingService reads business/staff versions before acquiring the employee lock.
Inside the transaction it rereads all eligibility flags and terms, then locks the
business coordination row followed by the staff coordination row and checks versions
before saving. StaffManagementService already independently increments the affected
staff version before waiting for the employee lock on deactivation. Reactivation
does not increment. Version publication can survive a later failed mutation.

## Individual offering service

OfferingActivationService follows that existing staff-deactivation contract:

1. Refresh staff and check owner/linked-active-employee access.
2. Read a fresh offering snapshot. An already inactive offering is a no-op.
3. For active-to-inactive changes, independently publish the staff version increment.
4. Begin the mutation transaction and acquire the employee lock.
5. Reload staff/offering, recheck permissions and apply the explicit target status.
6. Save and commit before returning the existing offering's DTO.

Reactivation requires an active shared service; an owner may still prepare an
inactive employee's offering without activating that employee. IDs, prices,
durations and accepted booking snapshots are preserved. No status is cascaded.
The singleton business version and unrelated employees' versions are unchanged.

OfferingActivationServiceTests verifies permissions, version scope, no-op behavior,
missing resources, inactive parent rejection, stale tracked state, snapshots and
rollback with an already published version. These service tests do not claim
coverage of joint booking races; the remaining acceptance work is listed below.

## Shared-service implementation

SharedServiceActivationService requires the owner and uses B's unchanged
transaction-scoped ICatalogServiceLock. Offering creation takes the same gate
before the employee lock; updates of existing terms retain their employee lock.

Deactivation uses a membership/publication loop:

1. Begin a read transaction, acquire the shared-service gate, check the owner,
   reload the service, and return a no-op if its flag already matches the target.
2. Read all linked staff IDs, including inactive employees and offerings, in one
   deterministic order. Find IDs not yet invalidated by this request.
3. If any are missing, dispose the read transaction and service gate, then publish
   their staff versions through the same scoped coordination repository/context.
   These increments run without an active transaction and commit independently.
4. Reacquire the gate and reload both the flag and membership. A new offering may
   have been created during publication; publish any newly linked staff and retry.
5. Once every current link is covered, retain the gate, take the ordered employee
   locks, recheck the owner, reload the service, change only its flag, and commit.

Reactivation needs no invalidation and completes in one gated transaction. No
individual offering flag or accepted booking snapshot is cascaded or rewritten.
An already matching flag publishes no versions when first observed under the gate.
Concurrent authorized deactivations may each publish before one observes the other's
committed status; conservative invalidations can therefore outlive a no-op, just as
published versions intentionally survive failed or cancelled mutations in A's contract.
The singleton business version is unchanged. Staff-version granularity can also
invalidate in-flight bookings for other services of an affected employee.

The original second-scope publication held the mutation connection/gate while trying
to rent another connection. A real Max Pool Size=1 regression reproduced Npgsql pool
exhaustion. Publication now needs only the current context's connection and occurs
outside the service gate/transaction. This removes that nested pool dependency while
preserving publication before any employee lock. A booking already holding its final
coordination locks may commit before a subsequent publication.

SharedServiceActivationTests covers owner access, version scope, inactive links,
no-op/reactivation, cached entities, rollback and booking preservation. Its final-gate
race observes the exact blocked PostgreSQL backend before releasing the gate, then
verifies that a creator cannot add an offering after the service becomes inactive.
SharedServiceActivationPoolTests uses dedicated real Npgsql pools to verify:

- deactivation and subsequent connection reuse with Max Pool Size=1;
- two requests completing with Max Pool Size=2 after the waiting request occupies
  the second connection at the real service gate;
- creation during publication with a one-connection pool, followed by a membership
  recheck and exactly one invalidation for each original/newly linked employee.

The duplicate-offering concurrency test still observes the service gate where the
second creator waits. No A/C/D schema or coordination implementation changes are needed.

## HTTP and Telegram controls

| Route | Required body | Access |
| --- | --- | --- |
| PUT /api/services/{serviceId}/activation | `{"isActive":true}` or `{"isActive":false}` | Owner |
| PUT /api/staff/{staffId}/services/{serviceId}/activation | Same explicit target | Owner or linked active employee |

Both routes return the existing DTO with HTTP 200 after commit. Missing/null/non-boolean
status and extra fields return 400. Credentials resolve the actor; body fields cannot
supply another identity, change prices or redirect the employee/service pair.
Missing resources and access/conflict errors use the existing shared mapping.

In `/services`, the owner has separate Activate/Deactivate buttons beside service
rename buttons. In `/offerings`, owner/employee activation actions sit beside the
existing term editor. A confirmation stores the explicit target and selected IDs.
Ordinary text never submits a confirmation. Back/Cancel use D's navigation.

A committed result is stored before sending and gets its own saved route. Failed
send retries restore that result without changing status again, even if an HTTP
operation changed it afterward. View services/offerings reads the current state;
Back does not leave completed forms in the overview ancestry. Confirmation buttons
remain bound to D's sender/chat/revision checks.

CatalogActivationEndpointsTests verifies roles, strict bodies, missing resources,
independent flags and unchanged terms. CatalogActivationTelegramTests covers failed
prompts, explicit confirmation, target preservation after concurrent changes,
foreign/cancelled buttons and reply retries after an opposite HTTP activation.

## Joint booking acceptance

CatalogActivationConcurrencyTests uses C's real BookingService, PostgreSQL locks
and coordination repository in separate scopes. Test decorators only pause progress;
they forward the real reads, version increments and lock acquisitions.

Six cases cover shared-service and individual-offering deactivation:

- With a booking paused after acquiring the staff lock, deactivation publishes the
  version before waiting for that same lock. The test observes the exact PostgreSQL
  waiter/holder relationship. The booking rejects the stale version, stores no row,
  and the waiting deactivation commits afterward.
- With a booking already holding its final coordination locks, the version increment
  waits for the booking's PostgreSQL backend. The booking commits its original
  price/duration/time snapshot before deactivation completes. Its idempotent replay
  returns the same ID; a new request is rejected as inactive.
- With a booking paused after its first version read, deactivation and reactivation
  both finish before it resumes. Although all eligibility flags are active again,
  the old confirmation is rejected. A fresh confirmation succeeds.

The unrelated employee and business versions remain unchanged. All paused tasks
are released and settled before scopes are disposed, including failure paths.
As a sensitivity check, temporarily omitting B's two version-publication calls
made both deactivate/reactivate tests fail because stale bookings were accepted.
The source files were restored before the final successful suite.

Validation on 2026-11-29, feature/erik-catalog-activation, including development e44bb32:

```sh
dotnet test AppointmentBooking.sln -c Release --nologo
```

734 tests passed: 170 unit and 564 integration, zero failures or skipped tests.
PostgreSQL tests used containers; Telegram tests used fake delivery.

## Remaining acceptance

Live Telegram smoke testing and team review of PR #34 remain outstanding.
PR #33 is merged. The separate schedule-rollback block is not included in this
branch's test count. The pool fix consumes A/C's existing coordination contract;
Aren can review the new publication order without changes to that implementation.
No A/C/D implementation or schema changes are part of these services or adapters.
