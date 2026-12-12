using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FamilyMoney.Configuration;
using FamilyMoney.DataAccess;
using FamilyMoney.Messages;
using FamilyMoney.Models;
using FamilyMoney.State;
using FamilyMoney.Utils;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace FamilyMoney.ViewModels;

public partial class AccountsViewModel : ViewModelBase
{
    private readonly AccountViewModel _total = new()
    {
        Name = "Всего",
        IsGroup = true,
    };

    private readonly IRepository _repository;
    private readonly IStateManager _stateManager;
    private readonly IAccountLocalSettingsStore _localSettings;
    private readonly IGlobalConfiguration _configuration;
    private readonly ILogger<AccountsViewModel>? _logger;
    private int _depositWarningDays;

    [ObservableProperty]
    public partial AccountViewModel? DraggingAccount { get; set; }

    [ObservableProperty]
    public partial bool ShowHidden { get; set; }

    [ObservableProperty]
    public partial bool ShowHiddenReorder { get; set; }

    public AccountViewModel? SelectedAccount
    {
        get
        {
            var state = _stateManager.GetMainState();
            if (state.SelectedAccountId != null)
            {
                var found = state.FlatAccounts.FirstOrDefault(a => a.Id == state.SelectedAccountId);
                return found;
            }

            return _total;
        }
        set
        {
            WeakReferenceMessenger.Default.Send(new AccountSelectMessage(value?.Id));
        }
    }

    public AccountsViewModel(
        IRepository repository,
        IStateManager stateManager,
        IAccountLocalSettingsStore localSettings,
        IGlobalConfiguration configuration,
        ILogger<AccountsViewModel>? logger = null)
    {
        _repository = repository;
        _stateManager = stateManager;
        _localSettings = localSettings;
        _configuration = configuration;
        _logger = logger;
        _depositWarningDays = configuration.Get().GetDepositWarningDays();

        SubscribeMessages();
    }

    public AccountViewModel Total
    {
        get => _total;
    }

    [RelayCommand]
    public async Task ShowHiddenAsync()
    {
        ShowHidden = !ShowHidden;
    }

    [RelayCommand]
    public async Task ReorderAsync()
    {
        ShowHiddenReorder = !ShowHiddenReorder;
    }

    [RelayCommand]
    public async Task NextAccountAsync()
    {
        SelectedAccount ??= Total;

        var flatAccounts = _stateManager.GetMainState().FlatAccounts.Where(a => ShowHidden || !a.IsHidden).ToList();
        var index = flatAccounts.IndexOf(SelectedAccount);
        if (index < flatAccounts.Count - 1)
        {
            SelectedAccount = flatAccounts[index + 1];
        }
        else
        {
            SelectedAccount = Total;
        }
    }

    [RelayCommand]
    public async Task PrevAccountAsync()
    {
        SelectedAccount ??= Total;

        var flatAccounts = _stateManager.GetMainState().FlatAccounts.Where(a => ShowHidden || !a.IsHidden).ToList();
        var index = flatAccounts.IndexOf(SelectedAccount);
        if (index == 0)
        {
            SelectedAccount = Total;
        }
        else if (index > 0)
        {
            SelectedAccount = flatAccounts[index - 1];
        }
        else
        {
            SelectedAccount = flatAccounts[^1];
        }
    }

    public IReadOnlyList<AccountViewModel> LoadAccounts()
    {
        _repository!.RecalculateAccountBalances();
        _total.Children.Clear();
        var accounts = _repository!.GetAccounts();
        _total.AddFromAccount(_repository, _localSettings, accounts);
        ApplyDepositWarningDays();
        RefreshVisibleOrder();

        return [.. _total.Children];
    }

    partial void OnShowHiddenChanged(bool value)
    {
        RefreshVisibleOrder();
    }

    /// <summary>
    /// Помечает последний видимый счёт каждой группы: у него не должно быть нижнего разделителя.
    /// </summary>
    private void RefreshVisibleOrder()
    {
        MarkLastVisible(_total.Children);

        foreach (var account in _total.Children)
        {
            MarkLastVisible(account.Children);
        }
    }

    private void MarkLastVisible(IEnumerable<AccountViewModel> accounts)
    {
        AccountViewModel? lastVisible = null;

        foreach (var account in accounts)
        {
            account.IsLastVisibleChild = false;

            if (ShowHidden || !account.IsHidden)
            {
                lastVisible = account;
            }
        }

        if (lastVisible != null)
        {
            lastVisible.IsLastVisibleChild = true;
        }
    }

    private void RecalcAccounts()
    {
        foreach (var account in Total.Children)
        {
            account.RecalcByChildren();
        }

        Total.RecalcByChildren();
    }

    private void SubscribeMessages()
    {
        WeakReferenceMessenger.Default.Register<AccountsViewModel, MainStateChangedMessage>(this, (a, m) =>
        {
            if (m?.State != null)
            {
                RefreshSelectedAccount(m.State.SelectedAccountId);
            }
        });

        WeakReferenceMessenger.Default.Register<AccountsViewModel, AccountSelectMessage>(this, (a, m) =>
        {
            if (m != null)
            {
                var state = _stateManager.GetMainState();
                _stateManager.SetMainState(
                    state with { SelectedAccountId = m.AccountId },
                    MainStateChangeReason.Selection);
            }
        });

        WeakReferenceMessenger.Default.Register<AccountsViewModel, AccountExpandMessage>(this, (a, m) =>
        {
            // Свёрнутость — локальная настройка устройства, в базу не пишем.
            if (m?.AccountId != null)
            {
                a._localSettings.SetExpanded(m.AccountId.Value, m.IsExpanded);
            }
        });

        WeakReferenceMessenger.Default.Register<AccountsViewModel, AccountHideMessage>(this, (a, m) =>
        {
            if (m?.AccountId != null)
            {
                a._localSettings.SetHidden(m.AccountId.Value, m.IsHidden);
                a.RefreshVisibleOrder();
            }
        });

        WeakReferenceMessenger.Default.Register<AccountsViewModel, TransactionChangedMessage>(this, (a, m) =>
        {
            if (m != null)
            {
                a._repository.RecalculateAccountBalances();
                a.RefreshAccountSumsFromRepository();
            }
        });

        WeakReferenceMessenger.Default.Register<AccountsViewModel, DepositWarningDaysChangedMessage>(this, (a, m) =>
        {
            a._depositWarningDays = m.Days;
            a.ApplyDepositWarningDays();
        });
    }

    private void ApplyDepositWarningDays()
    {
        Apply(_total);

        void Apply(AccountViewModel account)
        {
            account.SetDepositWarningDays(_depositWarningDays);
            foreach (var child in account.Children)
            {
                Apply(child);
            }
        }
    }

    private void RefreshAccountSumsFromRepository()
    {
        var accounts = _repository.GetAccounts().ToDictionary(a => a.Id);

        void UpdateRecursive(AccountViewModel viewModel)
        {
            foreach (var child in viewModel.Children)
            {
                UpdateRecursive(child);
            }

            if (viewModel.Id.HasValue && accounts.TryGetValue(viewModel.Id.Value, out var account))
            {
                viewModel.Sum = account.IsGroup
                    ? viewModel.Children.Where(c => !c.IsNotSummable).Sum(c => c.Sum)
                    : account.Sum;
            }
        }

        foreach (var child in Total.Children)
        {
            UpdateRecursive(child);
        }

        Total.RecalcByChildren();
    }

    [RelayCommand]
    public async Task AddGroupAsync()
    {
        var account = new AccountViewModel { IsGroup = true };
        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<AccountViewModel>(account));
        await AddNewAccountAsync(result, Total);
    }

    [RelayCommand]
    public async Task AddElementAsync()
    {
        var parent = SelectedAccount?.IsGroup == true ? SelectedAccount : (SelectedAccount?.Parent ?? Total);
        var account = new AccountViewModel();
        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<AccountViewModel>(account));
        await AddNewAccountAsync(result, parent);
    }

    /// <summary>
    /// Добавляет счёт, созданный в диалоге, в дерево и сохраняет его в базу.
    /// </summary>
    /// <remarks>
    /// Работа намеренно начинается с <see cref="Task.Yield"/>: результат диалога
    /// приходит из обработчика закрытия окна, а сохранение открывает базу и
    /// рассылает сообщения. Если делать это прямо в обработчике закрытия, любая
    /// заминка с файлом базы выглядит как зависшее окно, а исключение ломает
    /// закрытие диалога и оставляет главное окно заблокированным.
    /// </remarks>
    private async Task AddNewAccountAsync(AccountViewModel? result, AccountViewModel parent)
    {
        if (result == null)
        {
            return;
        }

        await Task.Yield();

        result.Id = Guid.NewGuid();
        result.Parent = parent;
        parent.Children.Add(result);

        try
        {
            result.SetDepositWarningDays(_depositWarningDays);
            Save(null, result);
            RefreshVisibleOrder();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to create account {AccountName}", result.Name);

            // Счёт не сохранился — не оставляем его в дереве как «фантом».
            parent.Children.Remove(result);
            RefreshVisibleOrder();
        }
    }

    [RelayCommand]
    public async Task EditAsync(AccountViewModel editAccount)
    {
        if (editAccount == Total || editAccount == null)
        {
            return;
        }

        var deleteBlocked = GetDeleteBlockedReason(editAccount);
        var account = new AccountViewModel()
        {
            Id = editAccount!.Id,
            Parent = editAccount.Parent,
            Name = editAccount.Name,
            Sum = editAccount.Sum,
            IsGroup = editAccount.IsGroup,
            ImageData = editAccount.ImageData,
            Icon = editAccount.Icon,
            IconColor = editAccount.IconColor,
            IsNotSummable = editAccount.IsNotSummable,
            EndsOn = editAccount.EndsOn,
            AnnualRateText = DepositCaptionFormatter.FormatRateInput(editAccount.AnnualRate),
            CanDelete = deleteBlocked == null,
            DeleteHint = deleteBlocked,
        };
        var result = await WeakReferenceMessenger.Default.Send(new ModelEditMessage<AccountViewModel>(account));

        if (result == null)
        {
            return;
        }

        // См. комментарий в AddNewAccountAsync: не работаем внутри обработчика
        // закрытия диалога.
        await Task.Yield();

        try
        {
            if (result.IsDeleted)
            {
                DeleteAccount(editAccount);
                return;
            }

            result.ImageData = await ImageNormalizer.NormalizeLegacyAsync(result.ImageData);
            Save(editAccount, result);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to save account {AccountName}", result.Name);
        }
    }

    /// <summary>
    /// Почему счёт нельзя удалить: <c>null</c> — можно. Удаляем только с нулевой суммой,
    /// а группу — только пустую, иначе вложенные счета останутся без родителя.
    /// </summary>
    public static string? GetDeleteBlockedReason(AccountViewModel account)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (account.Id == null)
        {
            return "Счёт ещё не сохранён";
        }

        if (account.Sum != 0)
        {
            return "Удалить можно только счёт с нулевой суммой";
        }

        if (account.IsGroup && account.Children.Count > 0)
        {
            return "Сначала перенесите счета из группы";
        }

        return null;
    }

    /// <summary>Мягкое удаление счёта: помечаем удалённым, убираем из дерева и из выделения.</summary>
    public void DeleteAccount(AccountViewModel account)
    {
        ArgumentNullException.ThrowIfNull(account);

        if (account.Id is not { } id || account == Total)
        {
            return;
        }

        _repository.DeleteAccount(id);

        account.Parent?.Children.Remove(account);

        var state = _stateManager.GetMainState();
        _stateManager.SetMainState(
            state with { Accounts = [.. Total.Children] },
            MainStateChangeReason.Accounts);

        if (state.SelectedAccountId == id)
        {
            WeakReferenceMessenger.Default.Send(new AccountSelectMessage(null));
        }

        RecalcAccounts();
        RefreshVisibleOrder();
    }

    public bool IsDestinationValid(AccountViewModel account, AccountViewModel destAccount)
    {
        if (account.IsGroup && !destAccount.IsGroup && destAccount.Parent != Total)
        {
            return false;
        }

        return true;
    }

    public void Drop(AccountViewModel account, AccountViewModel destAccount)
    {
        if (account == destAccount)
        {
            return;
        }

        if (account.IsGroup && (destAccount.IsGroup && destAccount != Total || !destAccount.IsGroup && destAccount.Parent == Total))
        {
            var index = Total.Children.IndexOf(account);
            var destIndex = Total.Children.IndexOf(destAccount);
            if (index < destIndex)
            {
                Total.Children.Insert(destIndex + 1, account);
                Total.Children.RemoveAt(index);
            }
            else
            {
                Total.Children.Insert(destIndex, account);
                Total.Children.RemoveAt(index + 1);
            }

            UpdateChildren(Total);
        }

        if (account.IsGroup && destAccount == Total)
        {
            Total.Children.Remove(account);
            Total.Children.Insert(0, account);

            UpdateChildren(Total);
        }

        if (!account.IsGroup && destAccount.IsGroup)
        {
            var oldParent = account.Parent!;
            account.Parent!.Children.Remove(account);
            destAccount.Children.Insert(0, account);
            account.Parent = destAccount;

            UpdateChildren(oldParent);
            UpdateChildren(destAccount);
        }

        if (!account.IsGroup && !destAccount.IsGroup)
        {
            var oldParent = account.Parent!;
            var destIndex = destAccount.Parent!.Children.IndexOf(destAccount);

            if (account.Parent == destAccount.Parent)
            {
                var index = account.Parent!.Children.IndexOf(account);
                if (index < destIndex)
                {
                    destAccount.Parent!.Children.Insert(destIndex + 1, account);
                    account.Parent!.Children.RemoveAt(index);
                }
                else
                {
                    destAccount.Parent!.Children.Insert(destIndex, account);
                    account.Parent!.Children.RemoveAt(index + 1);
                }
            }
            else
            {
                account.Parent!.Children.Remove(account);
                destAccount.Parent!.Children.Insert(destIndex, account);
            }
            account.Parent = destAccount.Parent!;

            UpdateChildren(oldParent);
            UpdateChildren(destAccount.Parent!);
        }

        RefreshVisibleOrder();
    }

    private void RefreshSelectedAccount(Guid? accountId)
    {
        Total!.IsSelected = !accountId.HasValue;
        foreach (var group in Total.Children)
        {
            group.IsSelected = group.Id == accountId;
            foreach (var account in group.Children)
            {
                account.IsSelected = account.Id == accountId;
            }
        }

        OnPropertyChanged(nameof(SelectedAccount));
    }

    private void Save(AccountViewModel? one, AccountViewModel other)
    {
        ArgumentNullException.ThrowIfNull(other, nameof(other));
        ArgumentNullException.ThrowIfNull(other.Id, $"{nameof(other)}.{nameof(other.Id)}");

        if (!ImageDataHelper.AreEqual(one?.ImageData, other.ImageData))
        {
            if (other.ImageData is { Length: > 0 })
            {
                using var stream = new MemoryStream(other.ImageData);
                _repository!.UpdateImage(other.Id.Value, other.Name, stream);
            }
            else if (one?.ImageData != null)
            {
                _repository!.RemoveImage(other.Id.Value);
            }
        }

        var endsOn = other.IsGroup ? null : other.EndsOn?.Date;
        var annualRate = other.IsGroup ? null : other.AnnualRate;

        if (one != null)
        {
            one.Name = other.Name;
            one.ImageData = other.ImageData;
            one.Icon = other.Icon;
            one.IconColor = other.IconColor;
            one.IsNotSummable = other.IsNotSummable;
            one.EndsOn = endsOn;
            one.AnnualRate = annualRate;
        }

        var existingAccount = _repository!.GetAccount(other.Id.Value);
        _repository!.UpdateAccount(new Models.Account
        {
            Id = other.Id.Value,
            ParentId = other.Parent?.Id,
            Name = other.Name,
            IsGroup = other.IsGroup,
            IsNotSummable = other.IsNotSummable,
            EndsOn = endsOn,
            AnnualRate = annualRate,
            Icon = other.Icon,
            IconColor = other.IconColor,
            Sum = other.IsGroup ? 0 : (existingAccount?.Sum ?? 0),
            Order = GetSiblingOrder(other.Parent ?? Total, other.Id),
        });

        RecalcAccounts();

        // Состояние рассылаем после записи в базу: подписчики не должны видеть
        // счёт, которого ещё нет в базе. Причина Accounts говорит им, что выборка
        // операций не изменилась и пересобирать её не нужно.
        var state = _stateManager.GetMainState();
        _stateManager.SetMainState(
            state with { Accounts = [.. Total.Children] },
            MainStateChangeReason.Accounts);
    }

    private void UpdateChildren(AccountViewModel account)
    {
        foreach (var child in account.Children)
        {
            Save(child, child);
        }
    }

    /// <summary>
    /// Позиция счёта среди соседей. Если счёта в родителе уже нет (например, его
    /// успели перенести), ставим в конец: исключение здесь сорвало бы сохранение.
    /// </summary>
    private static int GetSiblingOrder(AccountViewModel parent, Guid? accountId)
    {
        for (var index = 0; index < parent.Children.Count; index++)
        {
            if (parent.Children[index].Id == accountId)
            {
                return index;
            }
        }

        return parent.Children.Count;
    }
}
