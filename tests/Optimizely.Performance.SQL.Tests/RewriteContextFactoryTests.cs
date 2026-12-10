using System;
using System.IO;
using Optimizely.Performance.SQL.Rewriting;
using Xunit;

namespace Optimizely.Performance.SQL.Tests
{
    public class RewriteContextFactoryTests
    {
        private static string Write(string json)
        {
            var dir = Path.Combine(Path.GetTempPath(), "optiperf-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "approved.json"), json);
            return dir;
        }

        [Fact]
        public void Missing_file_gives_an_inert_context()
        {
            var context = RewriteContextFactory.Create(
                new RewriteOptions { ConfigurationPath = "nope.json" }, null, Path.GetTempPath());
            Assert.True(context.IsInert);
        }

        [Fact]
        public void Malformed_file_is_loud()
        {
            var dir = Write("{ not json");
            Assert.ThrowsAny<Exception>(() => RewriteContextFactory.Create(
                new RewriteOptions { ConfigurationPath = "approved.json" }, null, dir));
        }

        [Fact]
        public void Probe_is_wired_to_every_module_a_redirect_depends_on()
        {
            var dir = Write(@"{ ""statements"": [ { ""id"": ""P"", ""kind"": ""ProcedureRedirect"", ""procedure"": {
                ""originalName"": ""dbo.a"", ""replacementName"": ""a_v2"", ""originalBodyHash"": ""x"",
                ""dependencyHashes"": { ""fnHelper"": ""y"" } } } ] }");
            var context = RewriteContextFactory.Create(
                new RewriteOptions { ConfigurationPath = "approved.json" }, null, dir);
            Assert.True(context.Registry.HasProcedureRedirects);
            Assert.IsType<SqlServerCapabilityProvider>(context.CapabilityProvider);
        }

        [Fact]
        public void Probe_off_leaves_the_null_provider_and_null_options_are_rejected()
        {
            var context = RewriteContextFactory.Create(
                new RewriteOptions { ConfigurationPath = "nope.json", ProbeDatabaseCapabilities = false }, null, Path.GetTempPath());
            Assert.Same(NullCapabilityProvider.Instance, context.CapabilityProvider);
            Assert.Throws<ArgumentNullException>(() => RewriteContextFactory.Create(null));
        }
    }
}
