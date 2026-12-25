using System;
using System.Text.RegularExpressions;

namespace UCCP.Storage.SqlServer
{
    /// <summary>Naming and execution settings shared by every SQL Server store.</summary>
    public class SqlServerStoreOptions
    {
        private static readonly Regex IdentifierPattern = new Regex("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);

        /// <summary>Database schema owning the UCCP tables. Defaults to <c>dbo</c>.</summary>
        public string Schema { get; set; } = "dbo";

        /// <summary>Prefix applied to every table name. Defaults to <c>Uccp</c>.</summary>
        public string TablePrefix { get; set; } = "Uccp";

        /// <summary>Command timeout in seconds. Null uses the provider default.</summary>
        public int? CommandTimeoutSeconds { get; set; } = 30;

        /// <summary>Validates <see cref="Schema"/> and <see cref="TablePrefix"/> so they can be embedded safely in SQL text.</summary>
        public void Validate()
        {
            if (string.IsNullOrEmpty(Schema) || !IdentifierPattern.IsMatch(Schema))
            {
                throw new ArgumentException($"Schema '{Schema}' is not a valid SQL identifier (letters, digits and '_' only).", nameof(Schema));
            }

            if (TablePrefix == null || (TablePrefix.Length > 0 && !IdentifierPattern.IsMatch(TablePrefix)))
            {
                throw new ArgumentException($"TablePrefix '{TablePrefix}' is not a valid SQL identifier (letters, digits and '_' only).", nameof(TablePrefix));
            }
        }

        internal SqlServerStoreOptions Snapshot()
        {
            var copy = (SqlServerStoreOptions)MemberwiseClone();
            copy.Validate();
            return copy;
        }
    }
}
