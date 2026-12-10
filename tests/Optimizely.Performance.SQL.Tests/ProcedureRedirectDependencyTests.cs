using System.Collections.Generic;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Rewriting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    public class ProcedureRedirectDependencyTests
    {
        private const string OriginalHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string HelperHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

        private static SqlRewriteRegistry Registry(Dictionary<string, string> dependencies, bool shadow = false)
        {
            var document = new ApprovedSqlDocument
            {
                Statements = new[]
                {
                    new ApprovedStatement
                    {
                        Id = "OPT-TEST",
                        Kind = RewriteKind.ProcedureRedirect,
                        AppliesTo = CmsVersion.V12,
                        Procedure = new ProcedureRedirect
                        {
                            OriginalName = "netContentListPaged",
                            ReplacementName = "netContentListPaged_optiperf_v2",
                            OriginalBodyHash = OriginalHash,
                            DependencyHashes = dependencies,
                        },
                    },
                },
            };
            return new SqlRewriteRegistry(document, new RewriteOptions { Version = CmsVersion.V12, ShadowMode = shadow });
        }

        private static DatabaseCapabilities Database(params KeyValuePair<string, string>[] modules)
        {
            return new DatabaseCapabilities("SQL_Latin1_General_CP1_CI_AS", 16, 160, new string[0], modules);
        }

        private static KeyValuePair<string, string> Module(string name, string hash) => new KeyValuePair<string, string>(name, hash);

        private static readonly KeyValuePair<string, string> Original = Module("netContentListPaged", OriginalHash);
        private static readonly KeyValuePair<string, string> Replacement = Module("netContentListPaged_optiperf_v2", "cccc");

        [Fact]
        public void Redirects_when_every_dependency_matches()
        {
            var registry = Registry(new Dictionary<string, string> { ["GetListPropertiesOverThreshold"] = HelperHash });
            var result = registry.ResolveProcedure("dbo.netContentListPaged",
                Database(Original, Replacement, Module("GetListPropertiesOverThreshold", HelperHash)));

            Assert.Equal(RewriteOutcome.ProcedureRedirected, result.Reason);
            Assert.True(result.ShouldReplace);
            Assert.Equal("netContentListPaged_optiperf_v2", result.Sql);
        }

        [Fact]
        public void Dependency_name_match_ignores_case_and_schema()
        {
            var registry = Registry(new Dictionary<string, string> { ["[dbo].[getlistpropertiesoverthreshold]"] = HelperHash.ToUpperInvariant() });
            var result = registry.ResolveProcedure("netContentListPaged",
                Database(Original, Replacement, Module("GetListPropertiesOverThreshold", HelperHash)));

            Assert.Equal(RewriteOutcome.ProcedureRedirected, result.Reason);
        }

        [Fact]
        public void Withdraws_when_a_dependency_body_changed()
        {
            var registry = Registry(new Dictionary<string, string> { ["GetListPropertiesOverThreshold"] = HelperHash });
            var result = registry.ResolveProcedure("netContentListPaged",
                Database(Original, Replacement, Module("GetListPropertiesOverThreshold", "dddd")));

            Assert.Equal(RewriteOutcome.DependencyDrifted, result.Reason);
            Assert.False(result.ShouldReplace);
        }

        [Fact]
        public void Withdraws_when_a_dependency_is_missing()
        {
            var registry = Registry(new Dictionary<string, string> { ["GetListPropertiesOverThreshold"] = HelperHash });
            var result = registry.ResolveProcedure("netContentListPaged", Database(Original, Replacement));

            Assert.Equal(RewriteOutcome.DependencyDrifted, result.Reason);
        }

        [Fact]
        public void Withdraws_when_a_dependency_hash_is_empty()
        {
            var registry = Registry(new Dictionary<string, string> { ["GetListPropertiesOverThreshold"] = "" });
            var result = registry.ResolveProcedure("netContentListPaged",
                Database(Original, Replacement, Module("GetListPropertiesOverThreshold", HelperHash)));

            Assert.Equal(RewriteOutcome.DependencyDrifted, result.Reason);
        }

        [Fact]
        public void Original_drift_is_reported_before_dependency_drift()
        {
            var registry = Registry(new Dictionary<string, string> { ["GetListPropertiesOverThreshold"] = HelperHash });
            var result = registry.ResolveProcedure("netContentListPaged",
                Database(Module("netContentListPaged", "eeee"), Replacement));

            Assert.Equal(RewriteOutcome.OriginalProcedureDrifted, result.Reason);
        }

        [Fact]
        public void Redirects_without_dependencies_as_before()
        {
            var registry = Registry(null);
            var result = registry.ResolveProcedure("netContentListPaged", Database(Original, Replacement));

            Assert.Equal(RewriteOutcome.ProcedureRedirected, result.Reason);
        }

        [Fact]
        public void Shadow_mode_does_not_redirect_even_when_dependencies_match()
        {
            var registry = Registry(new Dictionary<string, string> { ["GetListPropertiesOverThreshold"] = HelperHash }, shadow: true);
            var result = registry.ResolveProcedure("netContentListPaged",
                Database(Original, Replacement, Module("GetListPropertiesOverThreshold", HelperHash)));

            Assert.Equal(RewriteOutcome.Shadowed, result.Reason);
            Assert.False(result.ShouldReplace);
        }

        [Fact]
        public void Dependency_hashes_round_trip_through_the_configuration_format()
        {
            const string json = @"{ ""schemaVersion"": 1, ""statements"": [ {
                ""id"": ""OPT-X"", ""kind"": ""ProcedureRedirect"", ""appliesTo"": ""V12"",
                ""procedure"": { ""originalName"": ""a"", ""replacementName"": ""b"", ""originalBodyHash"": ""h"",
                                 ""dependencyHashes"": { ""GetListPropertiesOverThreshold"": ""c90d"" } } } ] }";
            var document = ApprovedSqlLoader.Parse(json);

            Assert.Equal("c90d", document.Statements[0].Procedure.DependencyHashes["GetListPropertiesOverThreshold"]);
        }

        [Fact]
        public void Shipped_configuration_guards_opt_0001_on_the_helper_function()
        {
            var document = ApprovedSqlLoader.Load("config/approved-sql.json", System.AppContext.BaseDirectory);
            var opt1 = System.Array.Find(document.Statements, s => s.Id == "OPT-0001");

            Assert.Equal("netContentListPaged_optiperf_v2", opt1.Procedure.ReplacementName);
            Assert.Equal(64, opt1.Procedure.DependencyHashes["GetListPropertiesOverThreshold"].Length);
        }
    }
}
