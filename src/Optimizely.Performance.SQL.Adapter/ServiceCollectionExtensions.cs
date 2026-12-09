using System;
using System.Data.Common;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Diagnostics;
using Optimizely.Performance.SQL.Rewriting;

namespace Optimizely.Performance.SQL.Adapter
{
    /// <summary>
    /// Composition root for the rewrite shim.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The adapter is version-agnostic: it references no Optimizely assembly and no SqlClient
    /// package, and it is not named after a CMS version. It attaches to SqlClient's diagnostic
    /// listener (listener name <c>SqlClientDiagnosticListener</c>), which both
    /// <c>Microsoft.Data.SqlClient</c> and <c>System.Data.SqlClient</c> publish, and rewrites
    /// <c>CommandText</c> immediately before execution.
    /// </para>
    /// <para>
    /// A <see cref="DbProviderFactory"/> decorator is deliberately not used. CMS 12 casts the
    /// command to the sealed <c>SqlCommand</c> type in places such as
    /// <c>DataAccessBase.CreateDataAdapter</c>, so any wrapper fails at startup. The listener
    /// leaves the command object intact and is therefore safe with that code.
    /// </para>
    /// </remarks>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// Registers the rewrite context and attaches the SqlClient diagnostic interceptor.
        /// </summary>
        /// <param name="services">The application service collection.</param>
        /// <param name="configure">Optional configuration of <see cref="RewriteOptions"/>.</param>
        public static IServiceCollection AddOptimizelySqlRewrites(
            this IServiceCollection services,
            Action<RewriteOptions> configure = null)
        {
            if (services == null)
            {
                throw new ArgumentNullException(nameof(services));
            }

            var options = new RewriteOptions();
            configure?.Invoke(options);

            services.AddSingleton(options);
            services.TryAddSingleton(CreateContext);

            services.AddSingleton<SqlClientDiagnosticsInterceptor>();
            services.AddSingleton<IHostedService>(
                provider => provider.GetRequiredService<SqlClientDiagnosticsInterceptor>());

            services.AddHostedService<RewriteRegistrationVerifier>();

            return services;
        }

        private static RewriteContext CreateContext(IServiceProvider services)
        {
            var options = services.GetRequiredService<RewriteOptions>();

            // A missing file yields an empty document (safe); a malformed one throws, which
            // is surfaced at startup by the verifier resolving this context.
            var document = ApprovedSqlLoader.Load(options.ConfigurationPath);

            var observer = services.GetService<IRewriteObserver>();
            var registry = new SqlRewriteRegistry(document, options, observer);

            var procedures = (document.Statements ?? Array.Empty<ApprovedStatement>())
                .Where(statement => statement != null
                    && statement.Kind == RewriteKind.ProcedureRedirect
                    && statement.Procedure != null)
                .SelectMany(statement => new[]
                {
                    statement.Procedure.OriginalName,
                    statement.Procedure.ReplacementName
                }.Concat(statement.Procedure.DependencyHashes?.Keys ?? Enumerable.Empty<string>()))
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var capabilities = options.ProbeDatabaseCapabilities
                ? new SqlServerCapabilityProvider(procedures)
                : null;

            return new RewriteContext(registry, options, capabilities);
        }
    }
}
