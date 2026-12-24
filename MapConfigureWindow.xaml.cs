using System.Windows;

namespace ExifBatchEditor;

// File>Map>Configure - lets the user set the Google Maps API key through the UI instead of
// manually dropping a GoogleMapsApiKey.txt next to the exe (the only way to do this before
// this menu existed - see GoogleMapsApiKeyStore for where it's actually stored now, and why).
public partial class MapConfigureWindow : Window
{
    public MapConfigureWindow()
    {
        InitializeComponent();
        ApiKeyBox.Text = GoogleMapsApiKeyStore.TryRead() ?? "";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        string apiKey = ApiKeyBox.Text.Trim();
        if (apiKey.Length == 0)
        {
            ErrorText.Text = "Enter an API key.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        GoogleMapsApiKeyStore.Save(apiKey);
        DialogResult = true;
    }
}
