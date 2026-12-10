using System;
using System.Collections.Generic;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Rewriting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    public class ProcedureRedirectTests
    {
        private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        private static SqlRewriteRegistry Registry(Action<ApprovedStatement> tweak = null, Action<RewriteOptions> options = null)
        {
            var s = new ApprovedStatement
            {
                Id = "OPT-P",
                Kind = RewriteKind.ProcedureRedirect,
                Procedure = new ProcedureRedirect { OriginalName = "dbo.netThing", ReplacementName = "netThing_v2", OriginalBodyHash = Hash },
            };
            tweak?.Invoke(s);
            var o = new RewriteOptions();
            options?.Invoke(o);
            return new SqlRewriteRegistry(new ApprovedSqlDocument { Statements = new[] { s } }, o);
        }

        private static DatabaseCapabilities Db(params string[] present)
        {
            var modules = new List<KeyValuePair<string, string>>();
            foreach (var name in present) modules.Add(new KeyValuePair<string, string>(name, name == "netThing" ? Hash : "x"));
            return new DatabaseCapabilities("SQL_Latin1_General_CP1_CI_AS", 16, 160, new string[0], modules);
        }

        [Fact]
        public void Redirects_when_replacement_exists_and_original_unchanged()
        {
            var r = Registry().ResolveProcedure("netThing", Db("netThing", "netThing_v2"));
            Assert.True(r.ShouldReplace);
            Assert.Equal("netThing_v2", r.Sql);
            Assert.Equal(RewriteOutcome.ProcedureRedirected, r.Reason);
        }

        [Theory]
        [InlineData("[dbo].[NETTHING]")]
        [InlineData("dbo.netThing")]
        [InlineData("netthing")]
        public void Name_match_ignores_schema_brackets_and_case(string called)
        {
            Assert.True(Registry().ResolveProcedure(called, Db("netThing", "netThing_v2")).ShouldReplace);
        }

        [Fact]
        public void Missing_replacement_or_unprobed_database_leaves_the_shipped_procedure()
        {
            Assert.Equal(RewriteOutcome.ReplacementProcedureMissing, Registry().ResolveProcedure("netThing", Db("netThing")).Reason);
            Assert.Equal(RewriteOutcome.ReplacementProcedureMissing, Registry().ResolveProcedure("netThing", DatabaseCapabilities.Unknown).Reason);
            Assert.Equal(RewriteOutcome.ReplacementProcedureMissing, Registry().ResolveProcedure("netThing", null).Reason);
        }

        [Fact]
        public void Changed_original_is_drift_and_no_hash_means_no_redirect()
        {
            var changed = new DatabaseCapabilities("c", 16, 160, new string[0], new[]
            {
                new KeyValuePair<string, string>("netThing", "bbbb"),
                new KeyValuePair<string, string>("netThing_v2", "x"),
            });
            Assert.Equal(RewriteOutcome.OriginalProcedureDrifted, Registry().ResolveProcedure("netThing", changed).Reason);
            Assert.Equal(RewriteOutcome.OriginalProcedureDrifted,
                Registry(s => s.Procedure.OriginalBodyHash = null).ResolveProcedure("netThing", Db("netThing", "netThing_v2")).Reason);
        }

        [Fact]
        public void Unrelated_procedures_and_inactive_entries()
        {
            Assert.Same(RewriteResult.NoChange, Registry().ResolveProcedure("somethingElse", Db("netThing", "netThing_v2")));
            Assert.Same(RewriteResult.NoChange, Registry().ResolveProcedure(null, Db()));
            Assert.Equal(RewriteOutcome.NotActive,
                Registry(s => s.Enabled = false).ResolveProcedure("netThing", Db("netThing", "netThing_v2")).Reason);
            Assert.Same(RewriteResult.NoChange,
                Registry(null, o => o.Enabled = false).ResolveProcedure("netThing", Db("netThing", "netThing_v2")));
        }

        [Fact]
        public void Preconditions_apply_and_names_are_listed_for_the_probe()
        {
            var r = Registry(s => s.Preconditions = new RewritePreconditions { MinimumSqlServerMajorVersion = 99 });
            Assert.Equal(RewriteOutcome.PreconditionsNotMet, r.ResolveProcedure("netThing", Db("netThing", "netThing_v2")).Reason);
            Assert.True(r.HasProcedureRedirects);
            Assert.Contains("dbo.netThing", r.ProcedureNames);
            Assert.Contains("netThing_v2", r.ProcedureNames);
        }

        [Fact]
        public void Redirect_entries_with_missing_names_are_dropped()
        {
            Assert.False(Registry(s => s.Procedure.ReplacementName = null).HasProcedureRedirects);
            Assert.False(Registry(s => s.Procedure = null).HasProcedureRedirects);
        }
    }
}
