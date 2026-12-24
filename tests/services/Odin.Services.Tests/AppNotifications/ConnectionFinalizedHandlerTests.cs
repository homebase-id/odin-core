#nullable enable
using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUnit.Framework;
using Odin.Core.Identity;
using Odin.Core.Json;
using Odin.Core.Storage.PubSub;
using Odin.Services.AppNotifications.SystemNotifications;
using Odin.Services.AppNotifications.WebSocket;
using Odin.Services.Tenant.Container;

namespace Odin.Services.Tests.AppNotifications;

public class ConnectionFinalizedHandlerTests
{
    /// <summary>MediatR stops at a handler that throws, and the ones after this one reset the caches.</summary>
    [Test]
    public async Task AFailedPushIsNotThrownAtTheHandlersAfterIt()
    {
        var pubSub = Substitute.For<ITenantPubSub>();
        pubSub.PublishAsync(Arg.Any<string>(), Arg.Any<JsonEnvelope>()).ThrowsAsync(new InvalidOperationException("no pub/sub"));
        var dispatcher = new AppNotificationDispatcher(Substitute.For<ILogger<AppNotificationDispatcher>>(),
            Substitute.For<ITenantRootScope>(), pubSub,
            new SharedDeviceSocketCollection<AppNotificationHandler>(Substitute.For<ILogger<DeviceSocketCollection>>()));
        var handler = new AppNotificationHandler(Substitute.For<ILogger<AppNotificationHandler>>(), dispatcher,
            null!, null!, null!, null!, null!, null!, null!);

        await handler.Handle(new ConnectionFinalizedNotification { OdinId = new OdinId("sam.dotyou.cloud") });

        await pubSub.Received(1).PublishAsync(Arg.Any<string>(), Arg.Any<JsonEnvelope>());
    }
}
