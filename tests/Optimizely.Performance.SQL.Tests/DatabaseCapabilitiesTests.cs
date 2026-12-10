using System.Collections.Generic;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Rewriting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    public class DatabaseCapabilitiesTests
    {
        private static DatabaseCapabilities Db(string collation = "SQL_Latin1_General_CP1_CI_AS", int major = 16, int compat = 160, params string[] indexes)
        {
            return new DatabaseCapabilities(collation, major, compat, indexes);
        }

        [Fact]
        public void Unconditional_or_missing_preconditions_hold_even_when_unprobed()
        {
            Assert.True(DatabaseCapabilities.Unknown.Satisfies(null));
            Assert.True(DatabaseCapabilities.Unknown.Satisfies(new RewritePreconditions()));
        }

        [Fact]
        public void Any_real_precondition_fails_closed_when_unprobed()
        {
            Assert.False(DatabaseCapabilities.Unknown.Satisfies(new RewritePreconditions { MinimumSqlServerMajorVersion = 1 }));
            Assert.False(DatabaseCapabilities.Unknown.IsProbed);
        }

        [Theory]
        [InlineData("SQL_Latin1_General_CP1_CI_AS", true, true)]
        [InlineData("Latin1_General_100_CS_AS", false, false)]
        [InlineData("Latin1_General_CI_AI", true, true)]
        [InlineData("Latin1_General_CI_AS", true, false)]
        public void Collation_sensitivity_is_read_from_the_name(string collation, bool ci, bool _ignored)
        {
            Assert.Equal(ci, Db(collation).IsCaseInsensitive);
        }

        [Fact]
        public void Collation_preconditions()
        {
            Assert.False(Db("Latin1_General_CS_AS").Satisfies(new RewritePreconditions { RequiresCaseInsensitiveCollation = true }));
            Assert.True(Db("Latin1_General_CI_AI").Satisfies(new RewritePreconditions { RequiresAccentInsensitiveCollation = true }));
            Assert.False(Db("Latin1_General_CI_AS").Satisfies(new RewritePreconditions { RequiresAccentInsensitiveCollation = true }));
        }

        [Fact]
        public void Version_and_compatibility_floors()
        {
            Assert.True(Db(major: 11).Satisfies(new RewritePreconditions { MinimumSqlServerMajorVersion = 11 }));
            Assert.False(Db(major: 10).Satisfies(new RewritePreconditions { MinimumSqlServerMajorVersion = 11 }));
            Assert.True(Db(compat: 130).Satisfies(new RewritePreconditions { MinimumCompatibilityLevel = 130 }));
            Assert.False(Db(compat: 120).Satisfies(new RewritePreconditions { MinimumCompatibilityLevel = 130 }));
        }

        [Fact]
        public void Required_indexes_must_all_exist_case_insensitively()
        {
            var db = Db(indexes: new[] { "IDX_One", "IDX_Two" });
            Assert.True(db.Satisfies(new RewritePreconditions { RequiredIndexes = new[] { "idx_one", "IDX_TWO" } }));
            Assert.False(db.Satisfies(new RewritePreconditions { RequiredIndexes = new[] { "IDX_One", "IDX_Missing" } }));
            Assert.False(db.HasIndex(null));
        }

        [Fact]
        public void Module_lookup_ignores_schema_brackets_and_case()
        {
            var db = new DatabaseCapabilities("c", 16, 160, new string[0],
                new[] { new KeyValuePair<string, string>("dbo.MyProc", "abc") });
            Assert.True(db.HasProcedure("[dbo].[myproc]"));
            Assert.True(db.HasProcedure("MYPROC"));
            Assert.True(db.ProcedureBodyMatches("db.dbo.MyProc", "ABC"));
            Assert.False(db.ProcedureBodyMatches("MyProc", "abd"));
            Assert.False(db.ProcedureBodyMatches("MyProc", ""));
            Assert.False(db.ProcedureBodyMatches("Other", "abc"));
            Assert.False(db.HasProcedure(null));
        }
    }
}
