using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Threading;
using Microsoft.Data.SqlClient;
using Optimizely.Performance.SQL.Ado;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Rewriting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    /// <summary>A command that records what it was asked to run instead of running it.</summary>
    internal sealed class FakeCommand : DbCommand
    {
        private readonly SqlCommand _parameters = new SqlCommand();
        public string TextAtExecute;
        public string[] ParametersAtExecute;
        public bool Throw;
        public override string CommandText { get; set; }
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection { get { return _parameters.Parameters; } }
        protected override DbTransaction DbTransaction { get; set; }
        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() { return _parameters.CreateParameter(); }

        private void Record()
        {
            TextAtExecute = CommandText;
            var names = new List<string>();
            foreach (DbParameter p in Parameters) names.Add(p.ParameterName);
            ParametersAtExecute = names.ToArray();
            if (Throw) throw new InvalidOperationException("db down");
        }

        public override int ExecuteNonQuery() { Record(); return 7; }
        public override object ExecuteScalar() { Record(); return 7; }
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) { Record(); return new DataTable().CreateDataReader(); }
    }

    internal sealed class FixedProvider : IDatabaseCapabilityProvider
    {
        private readonly DatabaseCapabilities _caps;
        public int Calls;
        public FixedProvider(DatabaseCapabilities caps) { _caps = caps; }
        public DatabaseCapabilities GetCapabilities(DbConnection connection) { Calls++; return _caps; }
    }

    internal sealed class ThrowingProvider : IDatabaseCapabilityProvider
    {
        public DatabaseCapabilities GetCapabilities(DbConnection connection) { throw new InvalidOperationException("probe failed"); }
    }

    public class CommandTests
    {
        private static RewriteContext Context(IDatabaseCapabilityProvider provider = null, Action<RewriteOptions> tweak = null, ApprovedStatement[] statements = null)
        {
            var options = new RewriteOptions { AnnotateRewrittenSql = false };
            tweak?.Invoke(options);
            var registry = new SqlRewriteRegistry(
                new ApprovedSqlDocument { Statements = statements ?? new[] { RegistryTests.Statement() } }, options);
            return new RewriteContext(registry, options, provider ?? new FixedProvider(RegistryTests.Db));
        }

        private static (RewritingDbCommand wrapper, FakeCommand inner) Make(RewriteContext context, string text = RegistryTests.Original)
        {
            var inner = new FakeCommand { CommandText = text };
            return (new RewritingDbCommand(inner, context), inner);
        }

        [Fact]
        public void Matching_text_runs_rewritten_and_is_restored_afterwards()
        {
            var (cmd, inner) = Make(Context());
            Assert.Equal(7, cmd.ExecuteNonQuery());
            Assert.Equal(RegistryTests.Rewritten, inner.TextAtExecute);
            Assert.Equal(RegistryTests.Original, cmd.CommandText);
        }

        [Fact]
        public void Scalar_reader_and_async_paths_all_rewrite()
        {
            var (cmd, inner) = Make(Context());
            cmd.ExecuteScalar();
            Assert.Equal(RegistryTests.Rewritten, inner.TextAtExecute);
            inner.TextAtExecute = null;
            cmd.ExecuteReader().Dispose();
            Assert.Equal(RegistryTests.Rewritten, inner.TextAtExecute);
            inner.TextAtExecute = null;
            cmd.ExecuteNonQueryAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(RegistryTests.Rewritten, inner.TextAtExecute);
            inner.TextAtExecute = null;
            cmd.ExecuteScalarAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(RegistryTests.Rewritten, inner.TextAtExecute);
            inner.TextAtExecute = null;
            cmd.ExecuteReaderAsync().GetAwaiter().GetResult().Dispose();
            Assert.Equal(RegistryTests.Rewritten, inner.TextAtExecute);
            Assert.Equal(RegistryTests.Original, cmd.CommandText);
        }

        [Fact]
        public void Text_is_restored_even_when_execution_throws()
        {
            var (cmd, inner) = Make(Context());
            inner.Throw = true;
            Assert.Throws<InvalidOperationException>(() => cmd.ExecuteNonQuery());
            Assert.Equal(RegistryTests.Rewritten, inner.TextAtExecute);
            Assert.Equal(RegistryTests.Original, cmd.CommandText);
        }

        [Fact]
        public void Non_matching_text_is_untouched()
        {
            var (cmd, inner) = Make(Context(), "SELECT 2");
            cmd.ExecuteNonQuery();
            Assert.Equal("SELECT 2", inner.TextAtExecute);
        }

        [Fact]
        public void Shadow_mode_runs_the_original()
        {
            var (cmd, inner) = Make(Context(null, o => o.ShadowMode = true));
            cmd.ExecuteNonQuery();
            Assert.Equal(RegistryTests.Original, inner.TextAtExecute);
        }

        [Fact]
        public void A_failing_probe_fails_open_to_the_original_statement()
        {
            var (cmd, inner) = Make(Context(new ThrowingProvider()));
            Assert.Equal(7, cmd.ExecuteNonQuery());
            Assert.Equal(RegistryTests.Original, inner.TextAtExecute);
        }

        [Fact]
        public void Probe_off_means_preconditioned_entries_do_not_fire_but_plain_ones_do()
        {
            var provider = new FixedProvider(RegistryTests.Db);
            var plain = Make(Context(provider, o => o.ProbeDatabaseCapabilities = false));
            plain.wrapper.ExecuteNonQuery();
            Assert.Equal(RegistryTests.Rewritten, plain.inner.TextAtExecute);
            Assert.Equal(0, provider.Calls);

            var guarded = Make(Context(provider, o => o.ProbeDatabaseCapabilities = false,
                new[] { RegistryTests.Statement(s => s.Preconditions = new RewritePreconditions { RequiredIndexes = new[] { "ix" } }) }));
            guarded.wrapper.ExecuteNonQuery();
            Assert.Equal(RegistryTests.Original, guarded.inner.TextAtExecute);
        }

        [Fact]
        public void Inert_context_skips_the_probe_entirely()
        {
            var provider = new FixedProvider(RegistryTests.Db);
            var (cmd, inner) = Make(Context(provider, o => o.Enabled = false));
            cmd.ExecuteNonQuery();
            Assert.Equal(0, provider.Calls);
            Assert.Equal(RegistryTests.Original, inner.TextAtExecute);
        }

        [Fact]
        public void Table_direct_commands_are_never_rewritten()
        {
            var (cmd, inner) = Make(Context());
            cmd.CommandType = CommandType.TableDirect;
            cmd.ExecuteNonQuery();
            Assert.Equal(RegistryTests.Original, inner.TextAtExecute);
        }

        [Fact]
        public void Dropped_parameters_are_removed_for_the_run_and_restored_in_place()
        {
            var statement = RegistryTests.Statement(s => s.Variants = new[]
                { new StatementVariant { Id = "d", Sql = "V", DropsParameters = new[] { "@b" } } });
            var (cmd, inner) = Make(Context(null, null, new[] { statement }));
            foreach (var name in new[] { "@a", "@b", "@c" })
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = 1;
                cmd.Parameters.Add(p);
            }
            cmd.ExecuteNonQuery();
            Assert.Equal(new[] { "@a", "@c" }, inner.ParametersAtExecute);
            var after = new List<string>();
            foreach (DbParameter p in cmd.Parameters) after.Add(p.ParameterName);
            Assert.Equal(new[] { "@a", "@b", "@c" }, after);
        }

        [Fact]
        public void Procedure_commands_redirect_only_when_a_redirect_is_loaded_and_restore_the_name()
        {
            const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            var redirect = new ApprovedStatement
            {
                Id = "OPT-P",
                Kind = RewriteKind.ProcedureRedirect,
                Procedure = new ProcedureRedirect { OriginalName = "netThing", ReplacementName = "netThing_v2", OriginalBodyHash = hash },
            };
            var caps = new DatabaseCapabilities("c", 16, 160, new string[0], new[]
            {
                new KeyValuePair<string, string>("netThing", hash),
                new KeyValuePair<string, string>("netThing_v2", "x"),
            });

            var (cmd, inner) = Make(Context(new FixedProvider(caps), null, new[] { redirect }), "dbo.netThing");
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.ExecuteNonQuery();
            Assert.Equal("netThing_v2", inner.TextAtExecute);
            Assert.Equal("dbo.netThing", cmd.CommandText);

            // With only statement rewrites loaded, a procedure call must not even probe.
            var provider = new FixedProvider(caps);
            var (plain, plainInner) = Make(Context(provider), "dbo.netThing");
            plain.CommandType = CommandType.StoredProcedure;
            plain.ExecuteNonQuery();
            Assert.Equal(0, provider.Calls);
            Assert.Equal("dbo.netThing", plainInner.TextAtExecute);
        }

        [Fact]
        public void Registry_swap_takes_effect_for_the_next_command()
        {
            var context = Context();
            var (cmd, inner) = Make(context);
            cmd.ExecuteNonQuery();
            Assert.Equal(RegistryTests.Rewritten, inner.TextAtExecute);
            context.SwapRegistry(new SqlRewriteRegistry(ApprovedSqlLoader.Empty, new RewriteOptions()));
            cmd.ExecuteNonQuery();
            Assert.Equal(RegistryTests.Original, inner.TextAtExecute);
            Assert.Throws<ArgumentNullException>(() => context.SwapRegistry(null));
        }
    }
}
