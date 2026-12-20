using MediCare.BackgroundServices;
using MediCare.Repositories;
using MediCare.Repositories.Interfaces;
using MediCare.Service;
using MediCare.Services;
using MediCare.Services.Interfaces;

namespace MediCare.Extensions;

internal static class ServiceRegistration
{
    public static void AddMediCareServices(this IServiceCollection services, bool runReminderWorker = true)
    {
        services.AddScoped<IMedicineRepository, MedicineRepository>();
        services.AddScoped<IMedicineScheduleRepository, MedicineScheduleRepository>();
        services.AddScoped<IMedicineLogRepository, MedicineLogRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<ICaregiverPatientRepository, CaregiverPatientRepository>();
        services.AddScoped<ICaregiverService, CaregiverService>();

        // Service
        services.AddScoped<IMedicineService, MedicineService>();
        services.AddScoped<IMedicineScheduleService, MedicineScheduleService>();
        services.AddScoped<IMedicineLogService, MedicineLogService>();
        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<ICaregiverPatientService, CaregiverPatientService>();
        services.AddScoped<IAdherenceService, AdherenceService>();
        services.AddScoped<IJwtService, JwtService>();
        services.AddScoped<IEmailService, EmailService>();
        services.AddScoped<IAiChatService, AiChatService>();
        services.AddScoped<IProfileService, ProfileService>();
        services.AddSingleton<IProfileImageStore, ProfileImageStore>();
        services.AddSingleton<IPrescriptionDocumentStore, PrescriptionDocumentStore>();
        services.AddSingleton<ITimeZoneConversionService, TimeZoneConversionService>();
        services.AddScoped<ICaregiverAuthorizationService, CaregiverAuthorizationService>();

        // Background Service
        if (runReminderWorker)
            services.AddHostedService<MedicineReminderBackgroundService>();
    }
}
