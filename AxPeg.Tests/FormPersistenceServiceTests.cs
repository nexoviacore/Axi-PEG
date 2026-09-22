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
}
