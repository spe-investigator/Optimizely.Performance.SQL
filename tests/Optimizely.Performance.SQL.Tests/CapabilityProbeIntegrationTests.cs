using System;
using Microsoft.Data.SqlClient;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Rewriting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    /// <summary>
    /// Runs against a real CMS 12 database when OPTIPERF_TEST_DB holds a connection string;
    /// otherwise each test returns without asserting (xunit 2 has no runtime skip).
    /// </summary>
    public class CapabilityProbeIntegrationTests
    {
        private static string ConnectionString => Environment.GetEnvironmentVariable("OPTIPERF_TEST_DB");

        [Fact]
        public void Probe_hashes_functions_as_well_as_procedures()
        {
            if (string.IsNullOrEmpty(ConnectionString)) return;

            var provider = new SqlServerCapabilityProvider(new[] { "netContentListPaged", "GetListPropertiesOverThreshold" });
            using (var connection = new SqlConnection(ConnectionString))
            {
                connection.Open();
                var capabilities = provider.GetCapabilities(connection);

                Assert.True(capabilities.IsProbed);
                Assert.True(capabilities.HasProcedure("netContentListPaged"));
                Assert.True(capabilities.HasProcedure("GetListPropertiesOverThreshold"));
            }
        }

        [Fact]
        public void Shipped_hashes_match_the_test_database()
        {
            if (string.IsNullOrEmpty(ConnectionString)) return;

            var document = ApprovedSqlLoader.Load("config/approved-sql.json", AppContext.BaseDirectory);
            var opt1 = Array.Find(document.Statements, s => s.Id == "OPT-0001");
            var names = new System.Collections.Generic.List<string> { opt1.Procedure.OriginalName, opt1.Procedure.ReplacementName };
            names.AddRange(opt1.Procedure.DependencyHashes.Keys);

            using (var connection = new SqlConnection(ConnectionString))
            {
                connection.Open();
                var capabilities = new SqlServerCapabilityProvider(names).GetCapabilities(connection);
                var registry = new SqlRewriteRegistry(document, new RewriteOptions { Version = CmsVersion.V12 });

                Assert.Equal(RewriteOutcome.ProcedureRedirected, registry.ResolveProcedure("netContentListPaged", capabilities).Reason);
            }
        }
    }
}
