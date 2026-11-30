using System;
using System.Data.Common;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Optimizely.Performance.SQL.Ado;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Diagnostics;
using Optimizely.Performance.SQL.Rewriting;

namespace Optimizely.Performance.SQL.Adapter
{
    /// <summary>
    /// Composition root for the rewrite shim. It decorates the
    /// <see cref="DbProviderFactory"/> the host already registered, so every command the
    /// data layer creates flows through the shim without a call site changing.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The adapter is deliberately version-agnostic and references no Optimizely assembly.
    /// It works with any CMS version whose data access resolves a provider factory from the
    /// service container (CMS 12 does this in <c>EPiServer.Data.DataInitialization</c>, and
    /// CMS 11's equivalent can be wired the same way). Nothing here is named after a
    /// version, and no version-specific package is required.
    /// </para>
    /// <para>
    /// Call it after the host has registered its provider factory — for CMS 12, after
    /// <c>services.AddCms()</c>. A hosted-service verifier fails startup if the replacement
    /// did not take effect, because a shim that silently sits outside the command path is
    /// worse than one that refuses to start.
    /// </para>
    /// </remarks>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// Replaces the registered <see cref="DbProviderFactory"/> with a decorating one and
        /// registers the rewrite context it uses.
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

            var inner = ProviderFactoryLocator.Find(services);

            // Remove every existing registration, not just the first: a host that
            // registered the factory twice would otherwise leave one of them live and
            // silently bypass the shim.
            services.RemoveAll<DbProviderFactory>();
            services.AddSingleton<DbProviderFactory>(provider =>
                new RewritingDbProviderFactory(inner, provider.GetRequiredService<RewriteContext>()));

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
                })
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
