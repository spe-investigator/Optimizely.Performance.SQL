using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Optimizely.Performance.SQL.Rewriting;

namespace Optimizely.Performance.SQL.Adapter
{
    /// <summary>
    /// Proves at startup that the shim can intercept, and that the approved-SQL
    /// configuration loaded.
    /// </summary>
    /// <remarks>
    /// The failure this exists for is silent: a shim that never sees a command looks
    /// completely healthy while nothing is rewritten. Resolving the rewrite context here also
    /// moves configuration parsing from the first request to startup, so a malformed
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

            var sqlClientPresent = IsTypeAvailable("Microsoft.Data.SqlClient.SqlCommand", "Microsoft.Data.SqlClient")
                || IsTypeAvailable("System.Data.SqlClient.SqlCommand", "System.Data.SqlClient");

            if (sqlClientPresent)
            {
                return Task.CompletedTask;
            }

            FailureReason =
                "AddOptimizelySqlRewrites is registered but no SqlClient provider is loadable, so " +
                "there is no diagnostic listener to intercept. The shim only supports hosts whose " +
                "data access goes through Microsoft.Data.SqlClient or System.Data.SqlClient.";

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

        private static bool IsTypeAvailable(string typeName, string assemblyName)
        {
            return Type.GetType(typeName + ", " + assemblyName, throwOnError: false) != null;
        }
    }
}
