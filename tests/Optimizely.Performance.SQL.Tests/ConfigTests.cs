using System;
using System.IO;
using Optimizely.Performance.SQL.Configuration;
using Optimizely.Performance.SQL.Fingerprinting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    public class ConfigTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Blank_json_is_an_empty_document(string json)
        {
            Assert.Empty(ApprovedSqlLoader.Parse(json).Statements);
        }

        [Fact]
        public void Malformed_json_throws_from_Parse_but_TryLoad_reports_it()
        {
            Assert.ThrowsAny<Exception>(() => ApprovedSqlLoader.Parse("{ not json"));
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "{ not json");
                Assert.False(ApprovedSqlLoader.TryLoad(path, out var doc, out var error));
                Assert.NotNull(error);
                Assert.Empty(doc.Statements);
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void Missing_file_is_empty_not_an_error()
        {
            Assert.Empty(ApprovedSqlLoader.Load(Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid() + ".json")).Statements);
            Assert.Null(ApprovedSqlLoader.Resolve(null));
        }

        [Fact]
        public void Relative_paths_resolve_against_the_base_directory()
        {
            var resolved = ApprovedSqlLoader.Resolve("config/x.json", Path.GetTempPath());
            Assert.Equal(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "config", "x.json")), resolved);
        }

        [Fact]
        public void Document_round_trips_with_string_enums_and_tolerates_comments_and_casing()
        {
            var doc = new ApprovedSqlDocument
            {
                Statements = new[]
                {
                    new ApprovedStatement
                    {
                        Id = "OPT-R", AppliesTo = CmsVersion.V12, RewrittenSql = "SELECT 1",
                        Variants = new[] { new StatementVariant { Id = "v", Sql = "S", When = new[] { new VariantCondition { Parameter = "p", Test = ParameterTest.EqualsValue, Value = "1" } } } },
                    },
                },
            };
            var json = ApprovedSqlLoader.Serialize(doc);
            Assert.Contains("\"V12\"", json);
            Assert.Contains("\"EqualsValue\"", json);
            var back = ApprovedSqlLoader.Parse(json);
            Assert.Equal(CmsVersion.V12, back.Statements[0].AppliesTo);
            Assert.Equal(ParameterTest.EqualsValue, back.Statements[0].Variants[0].When[0].Test);

            var lenient = ApprovedSqlLoader.Parse("{ /* c */ \"Statements\": [ { \"ID\": \"X\", \"enabled\": false, }, ] }");
            Assert.Equal("X", lenient.Statements[0].Id);
            Assert.False(lenient.Statements[0].Enabled);
        }

        [Fact]
        public void Shipped_config_loads_and_every_entry_is_self_consistent()
        {
            var doc = ApprovedSqlLoader.Load("config/approved-sql.json", AppContext.BaseDirectory);
            Assert.NotEmpty(doc.Statements);
            foreach (var s in doc.Statements)
            {
                Assert.False(string.IsNullOrEmpty(s.Id));
                Assert.False(string.IsNullOrEmpty(s.ApprovalDocument));
                if (s.Kind == RewriteKind.StatementRewrite)
                {
                    Assert.False(string.IsNullOrEmpty(s.RewrittenSql));
                    if (!string.IsNullOrEmpty(s.OriginalSql) && SqlFingerprint.IsValid(s.Fingerprint))
                    {
                        Assert.Equal(SqlFingerprint.Compute(s.OriginalSql), s.Fingerprint);
                    }
                }
                else
                {
                    Assert.Equal(ModuleHash.Length, s.Procedure.OriginalBodyHash.Length);
                }
            }
        }
    }
}
