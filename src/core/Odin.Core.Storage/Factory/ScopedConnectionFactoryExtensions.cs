using System;
using System.Threading.Tasks;

namespace Odin.Core.Storage.Factory;

#nullable enable

public static class ScopedConnectionFactoryExtensions
{
    /// <summary>Runs <paramref name="action"/> once the scope's transaction commits, or now when there is none</summary>
    public static Task AfterCommitAsync(this IScopedConnectionFactory factory, Func<Task> action)
    {
        if (factory.HasTransaction)
        {
            factory.AddPostCommitAction(action);
            return Task.CompletedTask;
        }

        return action();
    }
}
