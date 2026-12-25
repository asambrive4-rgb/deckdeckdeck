// 역할: 화면에서 이탈하거나 앱이 종료될 때 진행 중인 비동기 작업을 안전하게 정리하기 위한 뷰모델 수명주기 계약을 정의합니다.
namespace DeckDeckDeck.App.ViewModels;

internal interface IViewDeactivationHandler
{
    void OnDeactivated();
}
