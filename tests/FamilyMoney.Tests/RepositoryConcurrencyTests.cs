using FamilyMoney.Configuration;
using FamilyMoney.DataAccess;
using FamilyMoney.Models;
using FamilyMoney.State;
using Microsoft.Extensions.Logging.Abstractions;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace FamilyMoney.Tests;

/// <summary>
/// Фоновая пересборка списка операций и сохранение счёта открывают базу
/// одновременно. В Direct-режиме второе подключение падало с sharing violation
/// (0x80070020), из-за чего сохранение счёта срывалось, а окно оставалось
/// заблокированным. Здесь проверяется, что параллельный доступ безопасен.
/// </summary>
public sealed class RepositoryConcurrencyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"fm-concurrency-{Guid.NewGuid():N}");

    public RepositoryConcurrencyTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Временная папка — не повод валить тест.
        }
    }

    [Fact]
    public async Task ParallelReadsAndWrites_DoNotFail()
    {
        var (repository, account) = CreateRepository();

        var errors = new ConcurrentBag<Exception>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var workers = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            var index = 0;
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    switch (worker)
                    {
                        case 0:
                            _ = repository.GetAccounts().ToList();
                            break;
                        case 1:
                            _ = repository.GetTransactions(new TransactionsFilter
                            {
                                PeriodFrom = DateTime.MinValue,
                                PeriodTo = DateTime.MaxValue,
                            }).ToList();
                            break;
                        case 2:
                            repository.UpdateAccount(new Account
                            {
                                Id = account.Id,
                                Name = "Основной " + index++,
                                Order = 0,
                            });
                            break;
                        default:
                            _ = repository.GetSyncChangesSince(DateTime.MinValue, 200);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);

        Assert.Empty(errors);
    }

    [Fact]
    public async Task ParallelApplyAndRead_DoNotFail()
    {
        var (repository, account) = CreateRepository();

        var errors = new ConcurrentBag<Exception>();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var writer = Task.Run(() =>
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    var id = Guid.NewGuid();
                    var delta = new Sync.SyncDelta
                    {
                        Revision = Guid.NewGuid().GetHashCode(),
                        DeviceId = "test",
                        Accounts =
                        {
                            new Models.Sync.SyncEntityRecord
                            {
                                Id = id,
                                EntityType = nameof(Account),
                                LastChange = DateTime.UtcNow,
                                DataJson = $"{{\"id\":\"{id}\",\"name\":\"Синхронизированный\",\"isGroup\":false}}",
                            },
                        },
                    };
                    repository.ApplySyncDelta(delta);
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
        });

        var reader = Task.Run(() =>
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    _ = repository.GetAccounts(includeDeleted: true).ToList();
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            }
        });

        await Task.WhenAll(writer, reader);

        Assert.Empty(errors);
        Assert.Contains(repository.GetAccounts(), item => item.Id == account.Id);
    }

    private (LiteDbRepository Repository, Account Account) CreateRepository()
    {
        var database = new DatabaseConfiguration
        {
            SyncId = Guid.NewGuid(),
            Name = "Concurrency",
            Path = Path.Combine(_root, "database.db"),
            BackupsFolder = "Backups",
            MaxBackups = 10,
        };

        var configuration = new FakeConfiguration(database);
        var repository = new LiteDbRepository(
            configuration,
            new AccountLocalSettingsStore(configuration),
            NullLogger<LiteDbRepository>.Instance);

        repository.UpdateDbSchema();

        var account = TestData.Account(Guid.NewGuid(), "Основной");
        repository.UpdateAccount(account);

        return (repository, account);
    }
}
