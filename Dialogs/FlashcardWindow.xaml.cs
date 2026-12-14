using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using SeewoInkBoard.Services;

namespace SeewoInkBoard.Dialogs;

public partial class FlashcardWindow : Window
{
    private readonly List<FlashcardDeck> _decks;
    private FlashcardDeck _currentDeck;
    private int _currentIndex;
    private bool _isShowingBack;
    private bool _isEditingExisting;

    public FlashcardWindow()
    {
        InitializeComponent();
        Services.TouchNumericDrag.AttachToWindow(this);
        WindowMotionHelper.AttachEntranceAnimation(this, useScale: false, slideY: 16.0, durationMs: 220);
        _decks = FlashcardService.LoadDecks();
        _currentDeck = _decks[0];
        RefreshDeckCombo();
        RenderCurrentCard();
    }

    private void RefreshDeckCombo()
    {
        DeckCombo.ItemsSource = null;
        DeckCombo.ItemsSource = _decks.Select(d => d.Name).ToList();
        int idx = _decks.IndexOf(_currentDeck);
        DeckCombo.SelectedIndex = Math.Max(0, idx);
    }

    private void RenderCurrentCard()
    {
        int total = _currentDeck.Cards.Count;
        int mastered = _currentDeck.Cards.Count(c => c.MasteryLevel >= 3);
        MasteryStatsText.Text = $"已掌握 {mastered} / {total}";

        if (total == 0)
        {
            SideTagText.Text = "空卡组";
            CardIndexText.Text = "0 / 0";
            CardContentText.Text = "当前卡组还没有卡片，点击右上角「新建卡片」添加。";
            FlipHintText.Text = "";
            BtnEditCard.IsEnabled = false;
            BtnDeleteCard.IsEnabled = false;
            RatingPanel.IsEnabled = false;
            return;
        }

        _currentIndex = Math.Clamp(_currentIndex, 0, total - 1);
        var card = _currentDeck.Cards[_currentIndex];

        string levelLabel = card.MasteryLevel switch
        {
            1 => " · 难",
            2 => " · 一般",
            3 => " · 已掌握",
            _ => ""
        };
        SideTagText.Text = (_isShowingBack ? "背面 · 答案" : "正面 · 问题") + levelLabel;
        CardIndexText.Text = $"{_currentIndex + 1} / {total}";
        CardContentText.Text = _isShowingBack ? card.Back : card.Front;
        FlipHintText.Text = _isShowingBack ? "点击底部评分并进入下一张，或点击卡片翻回正面" : "点击卡片或按空格键翻转查看答案";
        BtnEditCard.IsEnabled = true;
        BtnDeleteCard.IsEnabled = true;
        RatingPanel.IsEnabled = true;
    }

    private void FlipWithAnimation()
    {
        if (_currentDeck.Cards.Count == 0 || EditCardPanel.Visibility == Visibility.Visible)
            return;

        var shrink = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        shrink.Completed += (_, _) =>
        {
            _isShowingBack = !_isShowingBack;
            RenderCurrentCard();
            var expand = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            CardFlipScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, expand);
        };
        CardFlipScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, shrink);
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Services.TouchNumericDrag.SafeDragMove(this, e);
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private void DeckCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DeckCombo.SelectedIndex < 0 || DeckCombo.SelectedIndex >= _decks.Count)
            return;
        _currentDeck = _decks[DeckCombo.SelectedIndex];
        _currentIndex = 0;
        _isShowingBack = false;
        HideEditPanel();
        RenderCurrentCard();
    }

    private void BtnNewDeck_Click(object sender, RoutedEventArgs e)
    {
        string name = NewDeckBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
            return;

        var deck = new FlashcardDeck { Name = name };
        _decks.Add(deck);
        _currentDeck = deck;
        _currentIndex = 0;
        _isShowingBack = false;
        NewDeckBox.Text = string.Empty;
        FlashcardService.SaveDecks(_decks);
        RefreshDeckCombo();
        RenderCurrentCard();
    }

    private void StudyCard_Click(object sender, MouseButtonEventArgs e) => FlipWithAnimation();
    private void BtnFlipCard_Click(object sender, RoutedEventArgs e) => FlipWithAnimation();

    private void BtnPrevCard_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDeck.Cards.Count == 0) return;
        _currentIndex = (_currentIndex - 1 + _currentDeck.Cards.Count) % _currentDeck.Cards.Count;
        _isShowingBack = false;
        RenderCurrentCard();
    }

    private void BtnNextCard_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDeck.Cards.Count == 0) return;
        _currentIndex = (_currentIndex + 1) % _currentDeck.Cards.Count;
        _isShowingBack = false;
        RenderCurrentCard();
    }

    private void BtnRate_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDeck.Cards.Count == 0) return;
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int level))
        {
            var card = _currentDeck.Cards[_currentIndex];
            card.MasteryLevel = level;
            card.ReviewCount++;
            FlashcardService.SaveDecks(_decks);

            if (_currentDeck.Cards.Count > 1)
                _currentIndex = (_currentIndex + 1) % _currentDeck.Cards.Count;
            _isShowingBack = false;
            RenderCurrentCard();
        }
    }

    private void BtnAddCard_Click(object sender, RoutedEventArgs e)
    {
        _isEditingExisting = false;
        EditFrontBox.Text = string.Empty;
        EditBackBox.Text = string.Empty;
        StudyCardBorder.Visibility = Visibility.Collapsed;
        EditCardPanel.Visibility = Visibility.Visible;
        EditFrontBox.Focus();
    }

    private void BtnEditCard_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDeck.Cards.Count == 0) return;
        _isEditingExisting = true;
        var card = _currentDeck.Cards[_currentIndex];
        EditFrontBox.Text = card.Front;
        EditBackBox.Text = card.Back;
        StudyCardBorder.Visibility = Visibility.Collapsed;
        EditCardPanel.Visibility = Visibility.Visible;
        EditFrontBox.Focus();
    }

    private void BtnSaveCard_Click(object sender, RoutedEventArgs e)
    {
        string front = EditFrontBox.Text.Trim();
        string back = EditBackBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(front))
            return;

        if (_isEditingExisting && _currentIndex >= 0 && _currentIndex < _currentDeck.Cards.Count)
        {
            _currentDeck.Cards[_currentIndex].Front = front;
            _currentDeck.Cards[_currentIndex].Back = back;
        }
        else
        {
            _currentDeck.Cards.Add(new FlashcardItem { Front = front, Back = back });
            _currentIndex = _currentDeck.Cards.Count - 1;
        }

        _isShowingBack = false;
        FlashcardService.SaveDecks(_decks);
        HideEditPanel();
        RenderCurrentCard();
    }

    private void BtnCancelEdit_Click(object sender, RoutedEventArgs e) => HideEditPanel();

    private void BtnDeleteCard_Click(object sender, RoutedEventArgs e)
    {
        if (_currentDeck.Cards.Count == 0) return;
        _currentDeck.Cards.RemoveAt(_currentIndex);
        _currentIndex = Math.Max(0, Math.Min(_currentIndex, _currentDeck.Cards.Count - 1));
        _isShowingBack = false;
        FlashcardService.SaveDecks(_decks);
        RenderCurrentCard();
    }

    private void HideEditPanel()
    {
        EditCardPanel.Visibility = Visibility.Collapsed;
        StudyCardBorder.Visibility = Visibility.Visible;
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (EditCardPanel.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                HideEditPanel();
                e.Handled = true;
            }
            return;
        }

        switch (e.Key)
        {
            case Key.Space:
                FlipWithAnimation();
                e.Handled = true;
                break;
            case Key.Left:
                BtnPrevCard_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Right:
                BtnNextCard_Click(this, new RoutedEventArgs());
                e.Handled = true;
                break;
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
        }
    }
}
