using System.Data;
using AxPeg.Dtos;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services;
using Moq;
using Xunit;

namespace AxPeg.Tests;

public class FormPersistenceServiceTests
{
    [Fact]
    public async Task StoreTransAsync_updates_existing_legacy_row_in_one_transaction()
    {
        var existing = new DataTable();
        existing.Columns.Add("ordersid");
        existing.Rows.Add(10);
        var repository = new Mock<IStoreDataRepository>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.Setup(x => x.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync(existing);
        repository.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(1);
        var service = new FormPersistenceService(repository.Object);

        FormPersistenceResult result = await service.StoreTransAsync("app", "orders", new[]
        {
            new FieldRecord { TableName = "orders", FieldName = "ordersid", RecordId = 10, Value = "10", DataType = "n", RowNo = 1 },
            new FieldRecord { TableName = "orders", FieldName = "status", RecordId = 10, Value = "O'Brien", DataType = "c", RowNo = 1 }
        });

        Assert.Equal(10, result.RecordIds["orders:1"]);
        repository.Verify(x => x.BeginTransactionAsync(), Times.Once);
        repository.Verify(x => x.CommitTransactionAsync(), Times.Once);
        repository.Verify(x => x.ExecuteNonQueryAsync("UPDATE orders SET status = 'O''Brien' WHERE ordersid = 10"), Times.Once);
    }

    [Fact]
    public async Task StoreTransAsync_allocates_and_inserts_new_legacy_row()
    {
        var nextId = new DataTable();
        nextId.Columns.Add("id");
        nextId.Rows.Add(5);
        var notFound = new DataTable();
        var repository = new Mock<IStoreDataRepository>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.SetupSequence(x => x.ExecuteQueryAsync(It.IsAny<string>()))
            .ReturnsAsync(nextId)
            .ReturnsAsync(notFound);
        repository.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(1);
        var service = new FormPersistenceService(repository.Object);

        FormPersistenceResult result = await service.StoreTransAsync("app", "orders", new[]
        {
            new FieldRecord { TableName = "orders", FieldName = "description", Value = "new", DataType = "c", RowNo = 1 }
        });

        Assert.Equal(5, result.RecordIds["orders:1"]);
        repository.Verify(x => x.ExecuteNonQueryAsync("INSERT INTO orders (ordersid, description) VALUES (5, 'new')"), Times.Once);
    }

    [Fact]
    public async Task CancelTransAsync_marks_primary_record_cancelled_in_one_transaction()
    {
        var repository = new Mock<IStoreDataRepository>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.Setup(x => x.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(1);
        var service = new FormPersistenceService(repository.Object);

        await service.CancelTransAsync("app", "orders", 42, "O'Brien", "customer's request");

        repository.Verify(x => x.BeginTransactionAsync(), Times.Once);
        repository.Verify(x => x.ExecuteNonQueryAsync("UPDATE orders SET cancel = 'T', cancelremarks = 'customer''s request', username = 'O''Brien', modifiedon = CURRENT_TIMESTAMP WHERE ordersid = 42"), Times.Once);
        repository.Verify(x => x.CommitTransactionAsync(), Times.Once);
        repository.Verify(x => x.RollbackTransactionAsync(), Times.Never);
    }

    [Fact]
    public void EndSave_removes_deleted_rows_and_refreshes_persisted_field_state()
    {
        var service = new FormPersistenceService(new Mock<IStoreDataRepository>().Object);
        var retained = new FieldRecord { TableName = "orders", FieldName = "status", RowNo = 1, Value = "saved", IdValue = 7 };
        var deleted = new FieldRecord { TableName = "orders", FieldName = "description", RowNo = -1, Value = "removed" };

        IReadOnlyList<FieldRecord> result = service.EndSave(new[] { retained, deleted }, new FormPersistenceResult
        {
            RecordIds = new Dictionary<string, double> { ["orders:1"] = 42 }
        });

        FieldRecord field = Assert.Single(result);
        Assert.Equal(42, field.RecordId);
        Assert.Equal("saved", field.OldValue);
        Assert.Equal(7, field.OldIdValue);
    }

    [Fact]
    public async Task LoadTransAsync_reconstructs_field_records_from_primary_table_row()
    {
        var row = new DataTable();
        row.Columns.Add("ordersid", typeof(double));
        row.Columns.Add("status", typeof(string));
        row.Rows.Add(42d, "saved");
        var repository = new Mock<IStoreDataRepository>();
        repository.Setup(x => x.OpenConnectionAsync("app")).ReturnsAsync(true);
        repository.Setup(x => x.ExecuteQueryAsync("SELECT * FROM orders WHERE ordersid = 42")).ReturnsAsync(row);
        var service = new FormPersistenceService(repository.Object);

        IReadOnlyList<FieldRecord> fields = await service.LoadTransAsync("app", "orders", 42, frameNo: 3, rowNo: 1);

        Assert.Equal(2, fields.Count);
        FieldRecord status = Assert.Single(fields, field => field.FieldName == "status");
        Assert.Equal("saved", status.Value);
        Assert.Equal("saved", status.OldValue);
        Assert.Equal(42, status.RecordId);
        Assert.Equal(3, status.FrameNo);
    }
}
