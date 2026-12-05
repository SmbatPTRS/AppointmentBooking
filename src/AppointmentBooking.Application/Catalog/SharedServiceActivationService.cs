using AppointmentBooking.Application.Abstractions;
using AppointmentBooking.Application.Common;

namespace AppointmentBooking.Application.Catalog;

/// <summary>Owner-only shared eligibility changes with stable membership and ordered staff locks.</summary>
public sealed class SharedServiceActivationService(ICatalogRepository catalog, IAccessService access,
    IUnitOfWork unitOfWork, IStaffOperationLock staffLock, IBookingCoordinationRepository coordination,
    ICatalogServiceLock catalogLock)
{
    public async Task<ServiceDto> SetActiveAsync(Actor actor, Guid serviceId, bool isActive, CancellationToken ct)
    {
        await access.RequireOwnerAsync(actor, ct);
        if (serviceId == Guid.Empty) throw MissingService();
        var published = new HashSet<Guid>();
        while (true)
        {
            Guid[] pending;
            await using (var transaction = await unitOfWork.BeginTransactionAsync(ct))
            {
                await catalogLock.AcquireAsync(serviceId, ct);
                await access.RequireOwnerAsync(actor, ct);
                var service = await catalog.GetServiceForUpdateAsync(serviceId, ct) ?? throw MissingService();
                if (service.IsActive == isActive) return new(service.Id, service.Name, service.IsActive);

                // Creation takes this gate too. Recheck membership after every publication
                // interval so a new link cannot escape its employee's invalidation.
                var staffIds = (await catalog.ListStaffIdsForServiceAsync(serviceId, ct)).OrderBy(id => id).ToArray();
                pending = isActive ? [] : staffIds.Where(id => !published.Contains(id)).ToArray();
                if (pending.Length == 0)
                {
                    // Every linked employee has been invalidated before ANY staff lock.
                    foreach (var staffId in staffIds) await staffLock.AcquireAsync(staffId, ct);
                    await access.RequireOwnerAsync(actor, ct);
                    service = await catalog.GetServiceForUpdateAsync(serviceId, ct) ?? throw MissingService();
                    if (isActive) service.Activate();
                    else service.Deactivate();
                    await unitOfWork.SaveChangesAsync(ct);
                    await transaction.CommitAsync(ct);
                    return new(service.Id, service.Name, service.IsActive);
                }
            }
            // Dispose the read transaction/gate first. Publish independently through
            // the SAME scoped context, requiring no second connection from its pool.
            // Failed/cancelled mutations intentionally retain completed publications.
            foreach (var staffId in pending)
            {
                await coordination.IncrementStaffVersionAsync(staffId, ct);
                published.Add(staffId);
            }
        }
    }

    private static AppException MissingService() =>
        new(ErrorCodes.ServiceNotFound, "Service not found.", AppErrorKind.NotFound);
}
