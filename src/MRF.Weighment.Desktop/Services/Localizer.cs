using System.ComponentModel;
using System.Windows.Data;
using System.Windows.Markup;

namespace MRF.Weighment.Desktop.Services;

public enum UiLanguage
{
    English = 0,
    Hindi = 1,
}

/// <summary>
/// English/Hindi UI text, switchable at runtime (like the WSMS language button). Hindi strings
/// reuse the WSMS (WeighT360Pro) translations where they exist; the others are marked "new"
/// below and should be reviewed by a native speaker before go-live.
/// XAML: <c>Text="{services:Tr WeighmentEntry}"</c>. Code: <c>Localizer.Instance["Key"]</c>.
/// </summary>
public sealed class Localizer : INotifyPropertyChanged
{
    private static readonly Dictionary<string, (string En, string Hi)> Strings = new(StringComparer.Ordinal)
    {
        // Navigation / shell (WSMS)
        ["Weighment"] = ("Weighment", "वजन प्रविष्टि"),
        ["SlipHistory"] = ("Slip History", "पर्ची इतिहास"),
        ["TripSummary"] = ("Trip Summary", "ट्रिप सारांश"),
        ["Reports"] = ("Reports", "रिपोर्ट"),
        ["Vehicles"] = ("Vehicles", "वाहन"),
        ["Materials"] = ("Materials", "सामग्री"),
        ["Destinations"] = ("Destinations", "गंतव्य"),
        ["Settings"] = ("Settings", "सेटिंग्स"),
        ["Diagnostics"] = ("Diagnostics", "डायग्नोस्टिक्स"),
        ["Logout"] = ("Logout", "लॉग आउट"),
        ["WeighbridgeConnected"] = ("Weighbridge Connected", "कांटा जुड़ा हुआ है"),
        ["WeighbridgeDisconnected"] = ("Weighbridge Disconnected", "कांटा नहीं जुड़ा है"),
        ["VehicleTypes"] = ("Vehicle Types", "वाहन प्रकार"),

        // Navigation / shell (new)
        ["Sources"] = ("Sources", "स्रोत"),
        ["Hardware"] = ("Hardware", "हार्डवेयर"),
        ["NoWeighbridge"] = ("No weighbridge configured (manual entry)", "कोई कांटा कॉन्फ़िगर नहीं (मैनुअल प्रविष्टि)"),
        ["CloudNotConfigured"] = ("Cloud sync not configured", "क्लाउड सिंक कॉन्फ़िगर नहीं"),
        ["Users"] = ("Users", "उपयोगकर्ता"),
        ["Roles"] = ("Roles", "भूमिकाएँ"),
        ["ProjectData"] = ("Project Data", "प्रोजेक्ट डेटा"),
        ["CloudSync"] = ("Cloud Sync", "क्लाउड सिंक"),
        ["LanguageButton"] = ("हिन्दी", "English"),
        ["UpdateReady"] = ("New version ready:", "नया संस्करण तैयार:"),
        ["UpdateRestart"] = ("Restart to update", "अपडेट के लिए पुनः आरंभ करें"),

        // Weighment screen (WSMS)
        ["WeighmentEntry"] = ("Weighment Entry", "वजन प्रविष्टि"),
        ["Material"] = ("Material", "सामग्री"),
        ["Destination"] = ("Destination", "गंतव्य"),
        ["Remarks"] = ("Remarks", "टिप्पणियाँ"),
        ["LiveWeightIndicator"] = ("Live Weight Indicator", "लाइव वजन सूचक"),
        ["VehicleInfo"] = ("Vehicle Info", "वाहन जानकारी"),
        ["Number"] = ("Number:", "नंबर:"),
        ["Driver"] = ("Driver:", "ड्राइवर:"),
        ["WeightSummary"] = ("Weight Summary", "वजन सारांश"),
        ["Gross"] = ("Gross:", "सकल:"),
        ["TareColon"] = ("Tare:", "खाली:"),
        ["Net"] = ("Net:", "शुद्ध:"),
        ["Conn"] = ("● CONN", "● जुड़ा"),
        ["Read"] = ("● READ", "● पढ़ना"),
        ["Stab"] = ("● STAB", "● स्थिर"),
        ["VehicleType"] = ("Vehicle Type", "वाहन प्रकार"),
        ["Refresh"] = ("Refresh", "रिफ्रेश"),
        ["Operator"] = ("Operator", "ऑपरेटर"),

        // Weighment screen (new)
        ["Disc"] = ("● DISC", "● डिस्कनेक्ट"),
        ["Type"] = ("Type:", "प्रकार:"),
        ["Direction"] = ("Direction", "दिशा"),
        ["Sequence"] = ("Sequence", "क्रम"),
        ["VehicleLabel"] = ("Vehicle", "वाहन"),
        ["AutoFilledFromVehicle"] = ("Auto-filled from Vehicle", "वाहन से स्वतः भरा गया"),
        ["VehicleSearch"] = ("Vehicle (type to search)", "वाहन (खोजने के लिए टाइप करें)"),
        ["UnregisteredVehicle"] = ("Or unregistered vehicle number", "या अपंजीकृत वाहन नंबर"),
        ["DriverName"] = ("Driver Name", "ड्राइवर का नाम"),
        ["Source"] = ("Source", "स्रोत"),
        ["Supplier"] = ("Supplier", "आपूर्तिकर्ता"),
        ["Customer"] = ("Customer", "ग्राहक"),
        ["ManualGross"] = ("Manual gross weight", "मैनुअल सकल वजन"),
        ["ManualFirst"] = ("Manual first weight", "मैनुअल पहला वजन"),
        ["TareOverride"] = ("Tare override – leave empty to use the vehicle's stored tare", "खाली वजन बदलें – वाहन का सहेजा हुआ खाली वजन लेने के लिए खाली छोड़ें"),
        ["Manual"] = ("Manual", "मैनुअल"),
        ["UnderZero"] = ("⚠ Scale under-zero / negative weight", "⚠ कांटा शून्य से नीचे / नकारात्मक वजन"),
        ["UnderZeroHelp"] = ("Please zero / re-tare the weighbridge indicator.", "कृपया कांटे के इंडिकेटर को ज़ीरो / री-टेयर करें।"),
        ["SimulatorBanner"] = ("SIMULATOR – NOT A REAL WEIGHBRIDGE", "सिम्युलेटर – असली कांटा नहीं"),
        ["DriveOn"] = ("Drive on", "वाहन चढ़ाएँ"),
        ["Empty"] = ("Empty", "खाली करें"),
        ["SaveAndPrint"] = ("SAVE & PRINT SLIP", "सेव करें और पर्ची प्रिंट करें"),
        ["Clear"] = ("Clear", "साफ करें"),
        ["GenerateSlip"] = ("GENERATE SLIP", "पर्ची बनाएं"),
        ["Step1Gross"] = ("STEP 1: GROSS", "चरण 1: ग्रॉस"),
        ["Step1Tare"] = ("STEP 1: TARE", "चरण 1: टेयर"),
        ["FinalSlip"] = ("FINAL SLIP (STEP 2)", "अंतिम पर्ची (चरण 2)"),
        ["PrintLast"] = ("PRINT LAST", "पिछली प्रिंट करें"),
        ["ResetForm"] = ("Reset Form", "फॉर्म रीसेट करें"),
        ["TareWeight"] = ("Tare weight", "टेयर वजन"),
        ["CaptureTare"] = ("Capture Tare", "टेयर लें"),
        ["PendingTareVehicles"] = ("Pending Tare Vehicles", "टेयर के लिए लंबित वाहन"),
        ["NoPendingTare"] = ("No vehicles pending for tare weighment.", "टेयर वजन के लिए कोई वाहन लंबित नहीं है।"),
        ["NoPendingTareHelp"] = ("Save a loaded vehicle with \"Save Step 1 (Gross)\" to hold it here until it unloads.", "भरे वाहन को \"चरण 1 (ग्रॉस) सेव करें\" से रखें; खाली होने तक वह यहाँ रहेगा।"),
        ["Step1Indicator"] = ("STEP 1: CAPTURE FIRST WEIGHT FROM INDICATOR", "चरण 1: कांटे से पहला वजन लें"),
        ["Step1Manual"] = ("STEP 1: SAVE FIRST WEIGHT", "चरण 1: पहला वजन सेव करें"),
        ["Step2Indicator"] = ("STEP 2: SECOND WEIGHT FROM INDICATOR", "चरण 2: कांटे से दूसरा वजन लें"),
        ["Step2Manual"] = ("STEP 2: SAVE SECOND WEIGHT", "चरण 2: दूसरा वजन सेव करें"),
        ["OpenWeighments"] = ("Open weighments – waiting for second weight", "खुली प्रविष्टियाँ – दूसरे वजन की प्रतीक्षा"),
        ["SecondWeightFor"] = ("Second weight for slip", "पर्ची के लिए दूसरा वजन"),
        ["CancellationReason"] = ("Cancellation reason", "रद्द करने का कारण"),
        ["CancelWeighment"] = ("Cancel weighment", "प्रविष्टि रद्द करें"),
        ["PrintSlip"] = ("Print slip", "पर्ची प्रिंट करें"),
        ["MethodSingle"] = ("Single pass · tare from vehicle master", "एक बार तौल · वाहन मास्टर से खाली वजन"),
        ["MethodTwo"] = ("Two pass · first and second weight", "दो बार तौल · पहला और दूसरा वजन"),
    };

    private UiLanguage _language;

    private Localizer()
    {
    }

    public static Localizer Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public UiLanguage Language
    {
        get => _language;
        set
        {
            if (_language == value)
            {
                return;
            }

            _language = value;

            // "Item[]" refreshes every indexer binding; Language for code that listens.
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Language)));
        }
    }

    /// <summary>Translated text for the key; the key itself if unknown (visible, never blank).</summary>
    public string this[string key] =>
        Strings.TryGetValue(key, out var text) ? (_language == UiLanguage.Hindi ? text.Hi : text.En) : key;

    public static IReadOnlyCollection<string> Keys => Strings.Keys;

    /// <summary>Language from configuration ("hi", "hi-IN" → Hindi; anything else → English).</summary>
    public static UiLanguage FromCode(string? code) =>
        code is not null && code.StartsWith("hi", StringComparison.OrdinalIgnoreCase) ? UiLanguage.Hindi : UiLanguage.English;
}

/// <summary>XAML markup extension: <c>{services:Tr Key}</c> binds to the live translation.</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension()
    {
    }

    public TrExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding($"[{Key}]") { Source = Localizer.Instance, Mode = BindingMode.OneWay }.ProvideValue(serviceProvider);
}

/// <summary>Like <see cref="TrExtension"/> but upper-cased (field labels; Devanagari is unaffected).</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TrUpperExtension : MarkupExtension
{
    private static readonly IValueConverter Upper = new UpperConverter();

    public TrUpperExtension()
    {
    }

    public TrUpperExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding($"[{Key}]") { Source = Localizer.Instance, Mode = BindingMode.OneWay, Converter = Upper }.ProvideValue(serviceProvider);

    private sealed class UpperConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            (value as string)?.ToUpper(System.Globalization.CultureInfo.CurrentCulture) ?? string.Empty;

        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
