using System;
using System.Data;
using System.Globalization;
using System.Threading.Tasks;
using AxPeg.Exceptions;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using Microsoft.Extensions.Configuration;

namespace AxPeg.Lib
{
    /// <summary>
    /// Stand-in for the Axpert Gen_id and timestamp helpers.
    /// Gen_id (dbm.Gen_id, uDBManager) is not in the sources: the Delphi engine built ids from
    /// its connection's ConnectNo and an in-process counter (13 digits, e.g. 1075990000002),
    /// which a stateless service cannot reproduce. Ids come instead from the database's own
    /// record-id generator, FN_AXDBPUT_GETRECID (sequence seq_axdb_recordid), the generator
    /// ARM's AxPut uses: 15 digits, e.g. 100000000024442, unique across every AxPeg instance
    /// and ARM. Intentional parity deviation (recorded in conversion-matrix.md).
    /// "AxPeg:GenIdSql" overrides the SQL; "AxPeg:SiteNo" sets the site prefix (default 1).
    /// </summary>
    public sealed class AxRuntime : IAxRuntime
    {
        private readonly IStoreDataRepository _repository;
        private readonly string? _genIdSql;
        private readonly int _siteNo;

        public AxRuntime(IStoreDataRepository repository, IConfiguration configuration)
        {
            _repository = repository;
            _genIdSql = configuration["AxPeg:GenIdSql"];
            _siteNo = int.TryParse(configuration["AxPeg:SiteNo"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int siteNo) && siteNo >= 0
                ? siteNo
                : 1;
        }

        /// <summary>dbm.Gen_id(connection): a new record id from the Axpert record-id sequence, on the open connection.</summary>
        public async Task<string> GenerateIdAsync()
        {
            string sql = string.IsNullOrWhiteSpace(_genIdSql) ? await RecordIdSqlAsync() : _genIdSql;
            DataTable table = await _repository.ExecuteQueryAsync(sql);
            string id = table.Rows.Count > 0 && table.Rows[0][0] != DBNull.Value
                ? (Convert.ToString(table.Rows[0][0], CultureInfo.InvariantCulture) ?? string.Empty).Trim()
                : string.Empty;

            if (id == string.Empty)
            {
                throw new DatabaseException("Gen_id: the record-id generator returned no id (" + sql + ").");
            }

            return id;
        }

        public string GetDateTimeStampString() =>
            DateTime.Now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);

        /// <summary>ARMCommon Constants_SQL.AXPUT_GETRECORDIDS* for one id, per database type.</summary>
        private async Task<string> RecordIdSqlAsync()
        {
            string site = _siteNo.ToString(CultureInfo.InvariantCulture);
            string dbType = (await _repository.GetDbTypeAsync()).ToLowerInvariant().Replace(" ", string.Empty);

            if (dbType.StartsWith("oracle", StringComparison.Ordinal))
            {
                return "select column_value recordid from TABLE(FN_AXDBPUT_GETRECID(" + site + ", 1))";
            }

            if (dbType.Contains("mssql", StringComparison.Ordinal) || dbType.Contains("sqlserver", StringComparison.Ordinal))
            {
                return "exec FN_AXDBPUT_GETRECID @psiteno = " + site + ", @pnoofrows = 1";
            }

            return "select recordid from fn_axdbput_getrecid(" + site + ", 1)";
        }
    }
}
