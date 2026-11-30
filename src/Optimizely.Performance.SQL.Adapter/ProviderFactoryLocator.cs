using System;
using System.Data.Common;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Optimizely.Performance.SQL.Adapter
{
    /// <summary>
    /// Finds the provider factory the host uses, without referencing any SqlClient package.
    /// </summary>
    /// <remarks>
    /// The preferred source is the registration itself: CMS 12 registers
    /// <c>SqlClientFactory.Instance</c> as a singleton instance, which can be read straight
    /// from the service collection before it is replaced. Only when no instance registration
    /// exists do we fall back to reflection over the two SqlClient assembly names, so the
    /// adapter stays free of a compile-time dependency on either.
    /// </remarks>
    internal static class ProviderFactoryLocator
    {
        public static DbProviderFactory Find(IServiceCollection services)
        {
            foreach (var descriptor in services)
            {
                if (descriptor.ServiceType == typeof(DbProviderFactory)
                    && descriptor.ImplementationInstance is DbProviderFactory instance)
                {
                    return instance;
                }
            }

            return FindByReflection("Microsoft.Data.SqlClient.SqlClientFactory", "Microsoft.Data.SqlClient")
                ?? FindByReflection("System.Data.SqlClient.SqlClientFactory", "System.Data.SqlClient")
                ?? throw new InvalidOperationException(
                    "AddOptimizelySqlRewrites could not find the DbProviderFactory the host uses. " +
                    "Register it as a singleton instance before calling this method (CMS 12 does this " +
                    "in its data initialization), or ensure Microsoft.Data.SqlClient is loadable.");
        }

        private static DbProviderFactory FindByReflection(string typeName, string assemblyName)
        {
            var type = Type.GetType(typeName + ", " + assemblyName, throwOnError: false);
            var property = type?.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static);

            return property?.GetValue(null) as DbProviderFactory;
        }
    }
}
