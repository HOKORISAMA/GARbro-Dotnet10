using System.Windows.Controls;

namespace GameRes.Formats.GUI
{
    /// <summary>
    /// Interaction logic for CreateODNWidget.xaml
    /// </summary>
    public partial class CreateODNWidget : Grid
    {
        public CreateODNWidget ()
        {
            InitializeComponent ();
        }

        public Valkyria.OdnVersion Version
        {
            get
            {
                int index = VersionBox.SelectedIndex;
                return index >= 0 ? (Valkyria.OdnVersion)index : Valkyria.OdnVersion.V3;
            }
        }
    }
}
