using QuestPDF.Infrastructure;

namespace MRF.Weighment.Printing;

/// <summary>Applies the configured QuestPDF licence once, shared by every renderer in this project.</summary>
internal static class QuestPdfLicensing
{
    public static void Apply(QuestPdfLicense license) =>
        QuestPDF.Settings.License = license switch
        {
            QuestPdfLicense.Professional => LicenseType.Professional,
            QuestPdfLicense.Enterprise => LicenseType.Enterprise,
            _ => LicenseType.Community,
        };
}
