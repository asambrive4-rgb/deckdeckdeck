// 역할: 슬롯의 텍스트 스니펫 내용과 실행 동작을 설정하는 편집 팝업 화면의 코드 비하인드(이미지 드롭 및 Ctrl+V 이미지 붙여넣기)입니다.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DeckDeckDeck.App.ViewModels;

namespace DeckDeckDeck.App.Views;

public partial class SnippetEditView : UserControl
{
    public SnippetEditView()
    {
        InitializeComponent();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
        {
            return;
        }

        if (DataContext is not SnippetEditViewModel viewModel || !viewModel.CanPasteClipboardImage)
        {
            return;
        }

        try
        {
            if (Clipboard.ContainsImage() && !Clipboard.ContainsText())
            {
                viewModel.PasteImageFromClipboardCommand.Execute(null);
                e.Handled = true;
            }
        }
        catch
        {
            // 클립보드 접근 경합은 조용히 무시하고 기본 붙여넣기에 위임한다.
        }
    }

    private void ImageDropTarget_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void ImageDropTarget_Drop(object sender, DragEventArgs e)
    {
        if (DataContext is SnippetEditViewModel viewModel
            && e.Data.GetData(DataFormats.FileDrop) is string[] sourcePaths)
        {
            viewModel.DropImageFiles(sourcePaths);
        }

        e.Handled = true;
    }
}
