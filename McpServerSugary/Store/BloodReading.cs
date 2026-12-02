namespace McpServerSugary.Store;

// A finger-prick she took with a meter: the glucose in her blood at an instant, in mg/dL as every
// reading is kept. Apart from her sensor's readings on purpose: the sensor reads the fluid under the
// skin and lags her blood, most of all in a low, and a blood reading is what she checks it against.
// Nothing that reads the sensor (the curve, the figures, watches, the widget) reads these.
public class BloodReading : IPersonal
{
    public string UserId { get; set; } = "";
    public string TenantId { get; set; } = "";

    public Guid Id { get; set; }
    public DateTimeOffset MeasuredAt { get; set; }
    public double MgPerDl { get; set; }
    public string? Note { get; set; }
}