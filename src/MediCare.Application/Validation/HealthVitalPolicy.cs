using MediCare.DTOs;

namespace MediCare.Services;

public static class HealthVitalPolicy
{
    public static void Validate(HealthVitalDto dto, DateTime nowUtc)
    {
        if (dto.MeasuredAtUtc == default)
            throw new ArgumentException("Measurement time is required.");
        if (dto.MeasuredAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Measurement time must include a UTC offset.");
        var measured = dto.MeasuredAtUtc;
        if (measured > nowUtc.AddMinutes(5) || measured < nowUtc.AddYears(-10))
            throw new ArgumentException("Measurement time is outside the supported range.");
        if (!HasMeasurement(dto))
            throw new ArgumentException("Enter at least one vital measurement.");
        if (dto.Systolic.HasValue != dto.Diastolic.HasValue)
            throw new ArgumentException("Systolic and diastolic pressure must be recorded together.");
        if (dto.Systolic.HasValue && dto.Systolic <= dto.Diastolic)
            throw new ArgumentException("Systolic pressure must be greater than diastolic pressure.");
    }

    public static bool HasMeasurement(HealthVitalDto dto) =>
        dto.Systolic.HasValue || dto.Diastolic.HasValue || dto.HeartRate.HasValue ||
        dto.TemperatureCelsius.HasValue || dto.OxygenSaturation.HasValue ||
        dto.BloodGlucoseMgDl.HasValue || dto.WeightKg.HasValue;
}
