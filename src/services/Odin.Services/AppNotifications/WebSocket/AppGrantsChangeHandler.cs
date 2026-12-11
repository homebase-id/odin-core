using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Odin.Services.AppNotifications.ClientNotifications;
using Odin.Services.Mediator;

namespace Odin.Services.AppNotifications.WebSocket;

/// <summary>
/// Where an app's grants (<see cref="AppGrants"/>) may change: its registration, and any drive or circle, which may be one
/// it owns, or a drive anyone reads or one becoming zero knowledge, which every app's permissions show.  Each tells every
/// node to follow the change on its sockets (<see cref="AppNotificationDispatcher.PublishAppGrantsMayHaveChangedAsync"/>).
/// </summary>
public class AppGrantsChangeHandler(AppNotificationDispatcher dispatcher) :
    INotificationHandler<AppGrantsMayHaveChangedNotification>,
    INotificationHandler<DriveDefinitionAddedNotification>,
    INotificationHandler<CircleDefinitionChangedNotification>
{
    public Task Handle(AppGrantsMayHaveChangedNotification notification, CancellationToken cancellationToken) =>
        dispatcher.PublishAppGrantsMayHaveChangedAsync(notification.AppId);

    public Task Handle(DriveDefinitionAddedNotification notification, CancellationToken cancellationToken) =>
        dispatcher.PublishAppGrantsMayHaveChangedAsync(null);

    public Task Handle(CircleDefinitionChangedNotification notification, CancellationToken cancellationToken) =>
        dispatcher.PublishAppGrantsMayHaveChangedAsync(null);
}
