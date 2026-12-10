using Optimizely.Performance.SQL.Fingerprinting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    public class FingerprintTests
    {
        [Theory]
        [InlineData("select  a\r\n from   t", "SELECT A FROM T")]
        [InlineData("SELECT a -- trailing\nFROM t", "SELECT A FROM T")]
        [InlineData("SELECT /* c */ a FROM t", "SELECT A FROM T")]
        [InlineData("SELECT /* a /* nested */ still comment */ a FROM t", "SELECT A FROM T")]
        [InlineData("  select a  ", "SELECT A")]
        public void Normalize_folds_case_whitespace_and_comments(string sql, string expected)
        {
            Assert.Equal(expected, SqlNormalizer.Normalize(sql));
        }

        [Fact]
        public void Literals_keep_case_and_inner_whitespace()
        {
            Assert.Equal("SELECT 'a  B'", SqlNormalizer.Normalize("select 'a  B'"));
            Assert.Equal("SELECT N'x  y'", SqlNormalizer.Normalize("select n'x  y'"));
        }

        [Fact]
        public void Escaped_quotes_do_not_end_the_literal()
        {
            Assert.Equal("SELECT 'it''s  here' FROM T", SqlNormalizer.Normalize("select 'it''s  here' from t"));
        }

        [Fact]
        public void Comment_markers_inside_literals_are_data()
        {
            Assert.Equal("SELECT '-- not a comment'", SqlNormalizer.Normalize("select '-- not a comment'"));
            Assert.Equal("SELECT '/* x */'", SqlNormalizer.Normalize("select '/* x */'"));
        }

        [Fact]
        public void Bracketed_identifiers_keep_case_and_escaped_brackets()
        {
            Assert.Equal("SELECT [My Col]]x] FROM T", SqlNormalizer.Normalize("select [My Col]]x] from t"));
        }

        [Theory]
        [InlineData("SELECT 'unterminated")]
        [InlineData("SELECT [unterminated")]
        [InlineData("SELECT /* unterminated")]
        public void Malformed_text_never_throws(string sql)
        {
            Assert.NotNull(SqlNormalizer.Normalize(sql));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   \r\n ")]
        [InlineData("-- only a comment")]
        public void Empty_input_has_empty_fingerprint(string sql)
        {
            Assert.Equal(string.Empty, SqlFingerprint.Compute(sql));
        }

        [Fact]
        public void Formatting_changes_keep_the_fingerprint_and_content_changes_do_not()
        {
            var a = SqlFingerprint.Compute("SELECT a FROM t WHERE x = @p");
            Assert.Equal(a, SqlFingerprint.Compute("select a\r\nfrom t -- note\nwhere x=@p".Replace("x=@p", "x = @p")));
            Assert.NotEqual(a, SqlFingerprint.Compute("SELECT a FROM t WHERE x = @q"));
            Assert.NotEqual(a, SqlFingerprint.Compute("SELECT a FROM t WHERE x = 'abc'"));
            Assert.NotEqual(
                SqlFingerprint.Compute("SELECT 'abc'"),
                SqlFingerprint.Compute("SELECT 'ABC'"));
        }

        [Fact]
        public void Fingerprint_is_32_lowercase_hex_and_validated()
        {
            var f = SqlFingerprint.Compute("SELECT 1");
            Assert.Equal(SqlFingerprint.Length, f.Length);
            Assert.True(SqlFingerprint.IsValid(f));
            Assert.False(SqlFingerprint.IsValid(null));
            Assert.False(SqlFingerprint.IsValid(f.ToUpperInvariant()));
            Assert.False(SqlFingerprint.IsValid(f.Substring(1)));
            Assert.False(SqlFingerprint.IsValid(new string('g', 32)));
        }

        [Fact]
        public void ModuleHash_normalizes_line_endings_and_edges_only()
        {
            var lf = ModuleHash.Compute("CREATE PROC p\nAS\nSELECT 1");
            Assert.Equal(ModuleHash.Length, lf.Length);
            Assert.Equal(lf, ModuleHash.Compute("CREATE PROC p\r\nAS\r\nSELECT 1\r\n"));
            Assert.Equal(lf, ModuleHash.Compute("\n  CREATE PROC p\nAS\nSELECT 1  \n"));
            Assert.NotEqual(lf, ModuleHash.Compute("CREATE PROC p\nAS\nSELECT  1"));
            Assert.NotEqual(lf, ModuleHash.Compute("CREATE PROC p\nAS\n-- c\nSELECT 1"));
            Assert.Equal(string.Empty, ModuleHash.Compute(null));
            Assert.Equal(string.Empty, ModuleHash.Compute(""));
        }
    }
}
