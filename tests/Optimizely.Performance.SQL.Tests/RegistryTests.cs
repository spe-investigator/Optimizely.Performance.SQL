using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Diagnostics;
using Optimizely.Performance.SQL.Fingerprinting;
using Optimizely.Performance.SQL.Rewriting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    public class RegistryTests
    {
        internal const string Original = "SELECT a FROM t WHERE id = @id";
        internal const string Rewritten = "SELECT a FROM t WITH (INDEX(ix)) WHERE id = @id";

        internal static readonly DatabaseCapabilities Db = new DatabaseCapabilities("SQL_Latin1_General_CP1_CI_AS", 16, 160, new[] { "ix" });

        internal static ApprovedStatement Statement(Action<ApprovedStatement> tweak = null)
        {
            var s = new ApprovedStatement { Id = "OPT-T", OriginalSql = Original, RewrittenSql = Rewritten, AppliesTo = CmsVersion.All };
            tweak?.Invoke(s);
            return s;
        }

        internal static SqlRewriteRegistry Registry(ApprovedStatement[] statements, Action<RewriteOptions> tweak = null, IRewriteObserver observer = null)
        {
            var options = new RewriteOptions { AnnotateRewrittenSql = false };
            tweak?.Invoke(options);
            return new SqlRewriteRegistry(new ApprovedSqlDocument { Statements = statements }, options, observer);
        }

        private static SqlParameterCollection Params(params SqlParameter[] ps)
        {
            var cmd = new SqlCommand();
            cmd.Parameters.AddRange(ps);
            return cmd.Parameters;
        }

        [Fact]
        public void Matches_by_normalized_text_and_returns_the_rewrite()
        {
            var r = Registry(new[] { Statement() });
            var result = r.Resolve("select a   from t -- x\nwhere id = @id", null, Db);
            Assert.True(result.ShouldReplace);
            Assert.Equal(Rewritten, result.Sql);
            Assert.Equal(RewriteOutcome.Rewritten, result.Reason);
        }

        [Fact]
        public void Unmatched_text_and_empty_input_are_no_change()
        {
            var r = Registry(new[] { Statement() });
            Assert.Same(RewriteResult.NoChange, r.Resolve("SELECT 2", null, Db));
            Assert.Same(RewriteResult.NoChange, r.Resolve("", null, Db));
            Assert.Same(RewriteResult.NoChange, r.Resolve(null, null, Db));
        }

        [Fact]
        public void Disabled_shim_does_nothing()
        {
            var r = Registry(new[] { Statement() }, o => o.Enabled = false);
            Assert.Same(RewriteResult.NoChange, r.Resolve(Original, null, Db));
        }

        [Fact]
        public void Wrong_cms_version_or_disabled_entry_is_reported_not_active()
        {
            var v11 = Registry(new[] { Statement(s => s.AppliesTo = CmsVersion.V12) }, o => o.Version = CmsVersion.V11);
            Assert.Equal(RewriteOutcome.NotActive, v11.Resolve(Original, null, Db).Reason);
            Assert.Equal(0, v11.ActiveCount);
            Assert.Equal(1, v11.Count);

            var off = Registry(new[] { Statement(s => s.Enabled = false) });
            Assert.Equal(RewriteOutcome.NotActive, off.Resolve(Original, null, Db).Reason);
        }

        [Fact]
        public void Preconditions_are_enforced_and_unprobed_fails_closed()
        {
            var r = Registry(new[] { Statement(s => s.Preconditions = new RewritePreconditions { RequiredIndexes = new[] { "ix" } }) });
            Assert.True(r.Resolve(Original, null, Db).ShouldReplace);
            Assert.Equal(RewriteOutcome.PreconditionsNotMet, r.Resolve(Original, null, DatabaseCapabilities.Unknown).Reason);
            Assert.Equal(RewriteOutcome.PreconditionsNotMet, r.Resolve(Original, null, null).Reason);
            var noIndex = new DatabaseCapabilities("c", 16, 160, new string[0]);
            Assert.Equal(RewriteOutcome.PreconditionsNotMet, r.Resolve(Original, null, noIndex).Reason);
        }

        [Fact]
        public void Shadow_mode_resolves_but_does_not_replace()
        {
            var r = Registry(new[] { Statement() }, o => o.ShadowMode = true);
            var result = r.Resolve(Original, null, Db);
            Assert.False(result.ShouldReplace);
            Assert.Equal(RewriteOutcome.Shadowed, result.Reason);
        }

        [Fact]
        public void Annotation_prefixes_the_entry_and_variant_id()
        {
            var plain = Registry(new[] { Statement() }, o => o.AnnotateRewrittenSql = true).Resolve(Original, null, Db);
            Assert.StartsWith("/* opti-perf-sql:OPT-T */", plain.Sql);
            Assert.EndsWith(Rewritten, plain.Sql);

            var withVariant = Registry(new[] { Statement(s => s.Variants = new[] { new StatementVariant { Id = "v1", Sql = "SELECT 1" } }) },
                o => o.AnnotateRewrittenSql = true).Resolve(Original, null, Db);
            Assert.StartsWith("/* opti-perf-sql:OPT-T/v1 */", withVariant.Sql);
        }

        [Fact]
        public void Entry_without_any_sql_reports_no_variant_matched()
        {
            var r = Registry(new[] { Statement(s => s.RewrittenSql = null) });
            Assert.Equal(RewriteOutcome.NoVariantMatched, r.Resolve(Original, null, Db).Reason);
        }

        [Fact]
        public void Variant_selection_first_match_wins_and_default_is_fallback()
        {
            var statement = Statement(s => s.Variants = new[]
            {
                new StatementVariant { Id = "null", Sql = "V-NULL", When = new[] { new VariantCondition { Parameter = "p", Test = ParameterTest.IsNull } } },
                new StatementVariant { Id = "five", Sql = "V-FIVE", When = new[] { new VariantCondition { Parameter = "@P", Test = ParameterTest.EqualsValue, Value = "5" } } },
            });
            var r = Registry(new[] { statement });

            Assert.Equal("V-NULL", r.Resolve(Original, Params(new SqlParameter("@p", DBNull.Value)), Db).Sql);
            Assert.Equal("V-NULL", r.Resolve(Original, Params(), Db).Sql); // absent counts as null
            Assert.Equal("V-FIVE", r.Resolve(Original, Params(new SqlParameter("p", 5)), Db).Sql);
            Assert.Equal(Rewritten, r.Resolve(Original, Params(new SqlParameter("@p", 6)), Db).Sql);
        }

        [Theory]
        [InlineData(ParameterTest.IsNotNull, true, false)]
        [InlineData(ParameterTest.IsPresent, true, true)]
        [InlineData(ParameterTest.IsAbsent, false, false)]
        public void Presence_and_null_tests(ParameterTest test, bool whenValue, bool whenNull)
        {
            var statement = Statement(s => s.Variants = new[]
            {
                new StatementVariant { Id = "v", Sql = "VARIANT", When = new[] { new VariantCondition { Parameter = "p", Test = test } } },
            });
            var r = Registry(new[] { statement });
            Assert.Equal(whenValue, r.Resolve(Original, Params(new SqlParameter("@p", 1)), Db).Sql == "VARIANT");
            Assert.Equal(whenNull, r.Resolve(Original, Params(new SqlParameter("@p", DBNull.Value)), Db).Sql == "VARIANT");
        }

        [Fact]
        public void All_conditions_must_hold()
        {
            var statement = Statement(s => s.Variants = new[]
            {
                new StatementVariant
                {
                    Id = "v", Sql = "VARIANT",
                    When = new[]
                    {
                        new VariantCondition { Parameter = "a", Test = ParameterTest.IsNotNull },
                        new VariantCondition { Parameter = "b", Test = ParameterTest.IsNull },
                    },
                },
            });
            var r = Registry(new[] { statement });
            Assert.Equal("VARIANT", r.Resolve(Original, Params(new SqlParameter("a", 1), new SqlParameter("b", DBNull.Value)), Db).Sql);
            Assert.Equal(Rewritten, r.Resolve(Original, Params(new SqlParameter("a", 1), new SqlParameter("b", 2)), Db).Sql);
        }

        [Fact]
        public void Equals_value_is_culture_invariant()
        {
            var statement = Statement(s => s.Variants = new[]
            {
                new StatementVariant { Id = "d", Sql = "DEC", When = new[] { new VariantCondition { Parameter = "x", Test = ParameterTest.EqualsValue, Value = "1.5" } } },
            });
            var r = Registry(new[] { statement });
            var saved = System.Threading.Thread.CurrentThread.CurrentCulture;
            try
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("sv-SE");
                Assert.Equal("DEC", r.Resolve(Original, Params(new SqlParameter("x", 1.5m)), Db).Sql);
            }
            finally
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = saved;
            }
        }

        [Fact]
        public void Variants_without_sql_are_skipped_and_dropped_parameters_are_surfaced()
        {
            var statement = Statement(s => s.Variants = new[]
            {
                new StatementVariant { Id = "empty", Sql = "" },
                new StatementVariant { Id = "drop", Sql = "V", DropsParameters = new[] { "id" } },
            });
            var result = Registry(new[] { statement }).Resolve(Original, null, Db);
            Assert.Equal("V", result.Sql);
            Assert.Equal(new[] { "id" }, result.DroppedParameters);
            Assert.Equal("OPT-T/drop", result.DisplayId);
        }

        [Fact]
        public void Stored_fingerprint_is_used_when_valid_and_derived_when_not()
        {
            var good = SqlFingerprint.Compute(Original);
            Assert.True(Registry(new[] { Statement(s => { s.Fingerprint = good; s.OriginalSql = null; }) }).Resolve(Original, null, Db).ShouldReplace);
            Assert.True(Registry(new[] { Statement(s => s.Fingerprint = "not-a-fingerprint") }).Resolve(Original, null, Db).ShouldReplace);
        }

        [Fact]
        public void Last_duplicate_wins_and_junk_entries_are_ignored()
        {
            var first = Statement(s => { s.Id = "A"; s.RewrittenSql = "FIRST"; });
            var second = Statement(s => { s.Id = "B"; s.RewrittenSql = "SECOND"; });
            var r = Registry(new ApprovedStatement[] { first, null, new ApprovedStatement { Id = "empty" }, second });
            Assert.Equal("SECOND", r.Resolve(Original, null, Db).Sql);
            Assert.Equal(1, r.Count);
        }

        [Fact]
        public void Empty_registry_is_inert()
        {
            var r = Registry(new ApprovedStatement[0]);
            Assert.True(r.IsEmpty);
            Assert.False(r.HasProcedureRedirects);
            Assert.Empty(r.ProcedureNames);
            Assert.True(new SqlRewriteRegistry(null, null).IsEmpty);
        }

        private sealed class Recorder : IRewriteObserver
        {
            public readonly List<RewriteEvent> Events = new List<RewriteEvent>();
            public void OnRewriteEvaluated(RewriteEvent e) { Events.Add(e); }
        }

        [Fact]
        public void Observer_sees_matches_and_skips_but_not_misses()
        {
            var rec = new Recorder();
            var r = Registry(new[] { Statement() }, null, rec);
            r.Resolve("SELECT 2", null, Db);
            r.Resolve(Original, null, Db);
            Assert.Single(rec.Events);
            Assert.Equal(RewriteOutcome.Rewritten, rec.Events[0].Outcome);
            Assert.Equal("OPT-T", rec.Events[0].StatementId);
            Assert.Equal(Original, rec.Events[0].OriginalSql);
        }

        private sealed class Thrower : IRewriteObserver
        {
            public void OnRewriteEvaluated(RewriteEvent e) { throw new InvalidOperationException("boom"); }
        }

        [Fact]
        public void A_throwing_observer_cannot_break_the_rewrite()
        {
            var r = Registry(new[] { Statement() }, null, new Thrower());
            Assert.True(r.Resolve(Original, null, Db).ShouldReplace);
            var composite = new CompositeRewriteObserver(new Thrower(), new Recorder());
            composite.OnRewriteEvaluated(new RewriteEvent("x", RewriteOutcome.Rewritten, null, null, null));
        }
    }
}
