using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Optimizely.Performance.SQL.Ado;
using Optimizely.Performance.SQL.Rewriting;

namespace Optimizely.Performance.SQL.Adapter
{
    /// <summary>
    /// Proves at startup that the shim is actually in the command path, and that the
    /// approved-SQL configuration loaded.
    /// </summary>
    /// <remarks>
    /// The failure this exists for is silent: a later registration of
    /// <see cref="DbProviderFactory"/> wins the container, the decorator is never constructed,
    /// and every query runs unrewritten with no error anywhere. Resolving the rewrite context
    /// here also moves configuration parsing from the first request to startup, so a malformed
    /// <c>approved-sql.json</c> fails the deploy instead of being swallowed by the
    /// fail-open execution path.
    /// </remarks>
    public sealed class RewriteRegistrationVerifier : IHostedService
    {
        private readonly IServiceProvider _services;
        private readonly RewriteOptions _options;

        public RewriteRegistrationVerifier(IServiceProvider services, RewriteOptions options)
        {
            _services = services ?? throw new ArgumentNullException(nameof(services));
            _options = options ?? throw new ArgumentNullException(nameof(options));
        }

        /// <summary>Why the last verification failed, when it did.</summary>
        public string FailureReason { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // Force configuration loading: a malformed document throws here, at startup.
            _services.GetRequiredService<RewriteContext>();

            var factory = _services.GetService<DbProviderFactory>();

            if (factory is RewritingDbProviderFactory)
            {
                return Task.CompletedTask;
            }

            FailureReason =
                "AddOptimizelySqlRewrites is registered but the active DbProviderFactory is " +
                (factory == null ? "null" : factory.GetType().FullName) +
                ", so no command is intercepted. Register the extension after the host has " +
                "registered its provider factory (for CMS 12: after services.AddCms()), and make " +
                "sure nothing later replaces DbProviderFactory.";

            if (_options.FailIfNotIntercepting)
            {
                throw new InvalidOperationException(FailureReason);
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }
}
