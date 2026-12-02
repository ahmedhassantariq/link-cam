using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using LinkCam.Core;
using QRCoder;

namespace LinkCam.Views;

public partial class PairWindow : Window
{
    /// <summary>The user asked for a new key; the owner regenerates it and shows a new code.</summary>
    public bool ResetRequested { get; private set; }

    public PairWindow(PcIdentity identity)
    {
        InitializeComponent();
        PcNameText.Text = $"This PC: {identity.Name}";
        QrImage.Source = RenderQr(identity.QrPayload());
    }

    private static BitmapImage RenderQr(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(10);
        var image = new BitmapImage();
        using var stream = new MemoryStream(png);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Create a new key? Phones paired before will have to scan the new code.",
                "New pairing key", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        ResetRequested = true;
        Close();
    }
}
