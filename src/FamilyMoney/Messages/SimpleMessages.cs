using FamilyMoney.Models;
using FamilyMoney.State;
using System;

namespace FamilyMoney.Messages;

public record AccountSelectMessage(Guid? AccountId);

public record AccountExpandMessage(Guid? AccountId, bool IsExpanded);

public record AccountHideMessage(Guid? AccountId, bool IsHidden);

public record MainStateChangedMessage(MainState State, MainStateChangeReason Reason = MainStateChangeReason.Reload);

public record DatabaseChangedMessage;

public record DepositWarningDaysChangedMessage(int Days);

public record CategoryUpdateMessage(Guid? CategoryId);

public record SubCategoryRenamedMessage(Guid Id, string Name);

public record SubCategoriesMergedMessage(Guid TargetId, IReadOnlyList<Guid> RemovedIds);

public record TransactionChangedMessage(Transaction? Before, Transaction? After);

public record SetFocusOnMessage(string PropertyName);
