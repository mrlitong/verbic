using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Verbic;

// Translated from desktop/Verbic/DictionaryWordWindow.xaml.cs; ShowDialog<bool> returns
// true once the word is saved.
public partial class DictionaryWordWindow : Window
{
    readonly VocabularyStore store;
    readonly string original;

    internal DictionaryWordWindow(VocabularyStore store, string word)
    {
        this.store = store; original = word;
        InitializeComponent(); Word.Text = word;
        Opened += (_, _) => { Word.Focus(); Word.SelectAll(); };
    }

    internal void Save_Click(object? sender, RoutedEventArgs e)
    {
        try { store.Rename(original, Word.Text ?? ""); Close(true); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { Error.Text = error.Message; Word.Focus(); }
    }

    void Cancel_Click(object? sender, RoutedEventArgs e) => Close(false);
    void Drag(object? sender, PointerPressedEventArgs e) { if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e); }
}
