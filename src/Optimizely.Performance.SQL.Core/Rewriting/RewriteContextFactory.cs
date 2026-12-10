using System;
using System.Linq;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Diagnostics;

namespace Optimizely.Performance.SQL.Rewriting
{
    /// <summary>
    /// Builds a <see cref="RewriteContext"/> from options: loads the approved-SQL file, builds
    /// the registry and wires the capability probe to exactly the procedures under redirect.
    /// Shared by every host adapter so they cannot drift apart.
    /// </summary>
    public static class RewriteContextFactory
    {
        /// <summary>
        /// Creates the context. A missing configuration file yields an empty (inert) document;
        /// a malformed one throws, so a bad deployment is loud at startup rather than silent.
        /// </summary>
        public static RewriteContext Create(RewriteOptions options, IRewriteObserver observer = null, string baseDirectory = null)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            var document = ApprovedSqlLoader.Load(options.ConfigurationPath, baseDirectory);
            var registry = new SqlRewriteRegistry(document, options, observer);

            // Originals, replacements and the dependencies a replacement was written against.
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
