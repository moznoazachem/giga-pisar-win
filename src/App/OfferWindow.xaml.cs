// "A new speech model is out": shown once after an update, with Try and Not now.

using System.Windows;

namespace GigaPisar.App;

public partial class OfferWindow : Window
{
    /// <summary>True once the person chose to try the new model.</summary>
    public bool Accepted { get; private set; }

    public OfferWindow(Core.SpeechModel model)
    {
        InitializeComponent();
        int size = model.Megabytes;
        Title = L.T("Гига Писарь", "Giga Pisar");
        Heading.Text = L.T("Появилась новая модель распознавания", "A new speech model is out");
        Body.Text = L.T(
            "GigaAM v4 понимает английскую речь на уровне больших современных моделей и правильно пишет английские слова посреди русской речи. Русский тоже стал точнее, особенно сленг и рабочие термины. Скорость та же.\n\n"
            + $"Скачается {size} МБ. Прежняя модель останется на диске: если новая не понравится, вернуться можно в настройках одним щелчком.",
            "GigaAM v4 understands English speech on par with large modern models and gets English words inside Russian speech right. Russian is more accurate too, slang and work terms most of all. The speed is the same.\n\n"
            + $"The download is {size} MB. The previous model stays on the disk: if you do not like the new one, switch back in Settings with one click.");
        LaterButton.Content = L.T("Не сейчас", "Not now");
        TryButton.Content = L.T("Попробовать", "Try it");
    }

    private void Try_Click(object sender, RoutedEventArgs e)
    {
        Accepted = true;
        Close();
    }
}
