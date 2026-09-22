using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AxPeg.Dtos;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Interfaces;

namespace AxPeg.Services
{
    public class FormPersistenceService : IFormPersistenceService
    {
        private static readonly Regex IdentifierPart = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
        private readonly IStoreDataRepository _repository;

        public FormPersistenceService(IStoreDataRepository repository)
        {
            _repository = repository;
        }

        public async Task<FormPersistenceResult> StoreTransAsync(string appName, string primaryTableName, IReadOnlyCollection<FieldRecord> fields)
        {
            if (fields.Count == 0)
            {
                return new FormPersistenceResult();
            }

            ValidateIdentifier(primaryTableName);
            await _repository.OpenConnectionAsync(appName);
            await _repository.BeginTransactionAsync();
            try
            {
                foreach (FieldRecord deleted in fields.Where(field => field.RowNo < 0 && field.RecordId > 0)
                             .GroupBy(field => new { field.TableName, field.RecordId })
                             .Select(group => group.First()))
                {
                    ValidateIdentifier(deleted.TableName);
                    string idColumn = GetIdColumn(deleted.TableName);
                    await _repository.ExecuteNonQueryAsync($"DELETE FROM {deleted.TableName} WHERE {idColumn} = {ToNumber(deleted.RecordId)}");
                }

                var recordIds = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var group in fields.Where(field => field.RowNo >= 0 && !string.IsNullOrWhiteSpace(field.TableName))
                             .GroupBy(field => new { field.TableName, field.RowNo }))
                {
                    ValidateIdentifier(group.Key.TableName);
                    string tableName = group.Key.TableName;
                    string idColumn = GetIdColumn(tableName);
                    List<FieldRecord> rowFields = group.ToList();
                    double recordId = ResolveRecordId(rowFields, idColumn);
                    if (recordId <= 0)
                    {
                        recordId = await GetNextRecordIdAsync(tableName, idColumn);
                    }

                    bool exists = (await _repository.ExecuteQueryAsync($"SELECT {idColumn} FROM {tableName} WHERE {idColumn} = {ToNumber(recordId)}")).Rows.Count > 0;
                    if (exists)
                    {
                        string assignments = string.Join(", ", rowFields
                            .Where(field => !string.Equals(field.FieldName, idColumn, StringComparison.OrdinalIgnoreCase))
                            .Select(field => $"{ValidateAndReturnIdentifier(field.FieldName)} = {ToSqlValue(field)}"));
                        if (!string.IsNullOrWhiteSpace(assignments))
                        {
                            await _repository.ExecuteNonQueryAsync($"UPDATE {tableName} SET {assignments} WHERE {idColumn} = {ToNumber(recordId)}");
                        }
                    }
                    else
                    {
                        var columns = new List<string> { idColumn };
                        var values = new List<string> { ToNumber(recordId) };
                        foreach (FieldRecord field in rowFields.Where(field => !string.Equals(field.FieldName, idColumn, StringComparison.OrdinalIgnoreCase)))
                        {
                            columns.Add(ValidateAndReturnIdentifier(field.FieldName));
                            values.Add(ToSqlValue(field));
                        }
                        await _repository.ExecuteNonQueryAsync($"INSERT INTO {tableName} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", values)})");
                    }

                    recordIds[$"{tableName}:{group.Key.RowNo}"] = recordId;
                }

                await _repository.CommitTransactionAsync();
                return new FormPersistenceResult { RecordIds = recordIds };
            }
            catch
            {
                await _repository.RollbackTransactionAsync();
                throw;
            }
            finally
            {
                await _repository.CloseConnectionAsync();
            }
        }

        public async Task CancelTransAsync(string appName, string primaryTableName, double recordId, string userName, string remarks)
        {
            ValidateIdentifier(primaryTableName);
            if (recordId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(recordId), "A persisted record id is required to cancel a transaction.");
            }

            string idColumn = GetIdColumn(primaryTableName);
            await _repository.OpenConnectionAsync(appName);
            await _repository.BeginTransactionAsync();
            try
            {
                int affected = await _repository.ExecuteNonQueryAsync(
                    $"UPDATE {primaryTableName} SET cancel = 'T', cancelremarks = '{EscapeSql(remarks)}', username = '{EscapeSql(userName)}', modifiedon = CURRENT_TIMESTAMP WHERE {idColumn} = {ToNumber(recordId)}");
                if (affected == 0)
                {
                    throw new InvalidOperationException($"Cannot cancel {primaryTableName} record {recordId}: record was not found.");
                }

                await _repository.CommitTransactionAsync();
            }
            catch
            {
                await _repository.RollbackTransactionAsync();
                throw;
            }
            finally
            {
                await _repository.CloseConnectionAsync();
            }
        }

        public IReadOnlyList<FieldRecord> EndSave(IReadOnlyCollection<FieldRecord> fields, FormPersistenceResult persistenceResult)
        {
            var retained = new List<FieldRecord>();
            foreach (FieldRecord field in fields.Where(field => field.RowNo >= 0))
            {
                if (persistenceResult.RecordIds.TryGetValue($"{field.TableName}:{field.RowNo}", out double recordId))
                {
                    field.RecordId = recordId;
                }
                field.OldValue = field.Value;
                field.OldIdValue = field.IdValue;
                retained.Add(field);
            }
            return retained;
        }

        public async Task<IReadOnlyList<FieldRecord>> LoadTransAsync(string appName, string primaryTableName, double recordId, int frameNo = 0, int rowNo = 1)
        {
            ValidateIdentifier(primaryTableName);
            if (recordId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(recordId), "A persisted record id is required to load a transaction.");
            }

            string idColumn = GetIdColumn(primaryTableName);
            await _repository.OpenConnectionAsync(appName);
            try
            {
                var table = await _repository.ExecuteQueryAsync($"SELECT * FROM {primaryTableName} WHERE {idColumn} = {ToNumber(recordId)}");
                if (table.Rows.Count == 0)
                {
                    throw new InvalidOperationException($"Cannot load {primaryTableName} record {recordId}: record was not found.");
                }

                var fields = new List<FieldRecord>();
                foreach (System.Data.DataColumn column in table.Columns)
                {
                    object value = table.Rows[0][column];
                    fields.Add(new FieldRecord
                    {
                        TableName = primaryTableName,
                        FieldName = column.ColumnName,
                        DataType = GetDataType(column.DataType),
                        FrameNo = frameNo,
                        RowNo = rowNo,
                        RecordId = recordId,
                        IdValue = recordId,
                        Value = value == DBNull.Value ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
                        OldValue = value == DBNull.Value ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
                        OldIdValue = recordId
                    });
                }
                return fields;
            }
            finally
            {
                await _repository.CloseConnectionAsync();
            }
        }

        private async Task<double> GetNextRecordIdAsync(string tableName, string idColumn)
        {
            var table = await _repository.ExecuteQueryAsync($"SELECT COALESCE(MAX({idColumn}), 0) + 1 FROM {tableName}");
            return table.Rows.Count == 0 || !double.TryParse(table.Rows[0][0]?.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out double recordId)
                ? throw new InvalidOperationException($"Could not allocate a record id for {tableName}.")
                : recordId;
        }

        private static double ResolveRecordId(IEnumerable<FieldRecord> fields, string idColumn)
        {
            FieldRecord? record = fields.FirstOrDefault(field => field.RecordId > 0);
            if (record?.RecordId > 0)
            {
                return record.RecordId;
            }
            FieldRecord? idField = fields.FirstOrDefault(field => string.Equals(field.FieldName, idColumn, StringComparison.OrdinalIgnoreCase));
            return idField != null && double.TryParse(idField.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out double recordId) ? recordId : 0;
        }

        private static string GetIdColumn(string tableName) => ValidateAndReturnIdentifier(tableName) + "id";
        private static string ValidateAndReturnIdentifier(string identifier) { ValidateIdentifier(identifier); return identifier; }
        private static void ValidateIdentifier(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier) || !IdentifierPart.IsMatch(identifier)) throw new ArgumentException($"Invalid database identifier: {identifier}");
        }
        private static string ToNumber(double value) => value.ToString(CultureInfo.InvariantCulture);
        private static string EscapeSql(string value) => (value ?? string.Empty).Replace("'", "''");
        private static string GetDataType(Type type) =>
            type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(float) || type == typeof(double) || type == typeof(decimal) ? "n" : "c";
        private static string ToSqlValue(FieldRecord field)
        {
            if ((string.Equals(field.DataType, "n", StringComparison.OrdinalIgnoreCase) || string.Equals(field.DataType, "i", StringComparison.OrdinalIgnoreCase)) &&
                double.TryParse(field.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out double number)) return ToNumber(number);
            return $"'{field.Value.Replace("'", "''")}'";
        }
    }
}
