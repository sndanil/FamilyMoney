using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FamilyMoney.State;

public interface IStateManager
{
    MainState GetMainState();

    void SetMainState(MainState state);

    /// <summary>
    /// То же, но с причиной изменения: подписчики не пересобирают тяжёлые списки,
    /// если изменился только список счетов.
    /// </summary>
    void SetMainState(MainState state, MainStateChangeReason reason) => SetMainState(state);
}
