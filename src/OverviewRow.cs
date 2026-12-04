using System.ComponentModel;
using System.Windows.Media;

namespace DotWidget
{
    internal sealed class OverviewRow : INotifyPropertyChanged
    {
        public UtilityView View { get; set; }
        public string Title { get; set; }
        public Geometry Glyph { get; set; }
        private string detail;
        public string Detail
        {
            get { return detail; }
            set
            {
                if (detail == value) return;
                detail = value;
                if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Detail"));
            }
        }
        public event PropertyChangedEventHandler PropertyChanged;
    }

}
