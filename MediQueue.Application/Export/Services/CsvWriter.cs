using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using MediQueue.Domain.Entities;

namespace MediQueue.Application.Export.Services;

/// <summary>
/// Minimal RFC-4180 CSV writer with spreadsheet formula-injection neutralization.
/// Values starting with '=', '+', '-', '@', '\t', or '\r' are prefixed with a
/// single quote so Excel/Sheets never execute attacker-controlled formulas.
/// </summary>
public static class CsvWriter
{
    public static string Build(string[] header, IEnumerable<string?[]> rows)
    {
        var sb = new StringBuilder();
        sb.Append(EscapeRow(header)).Append('\n');
        foreach (var row in rows)
            sb.Append(EscapeRow(row)).Append('\n');
        return sb.ToString();
    }

    private static string EscapeRow(string?[] fields)
        => string.Join(",", fields.Select(EscapeField));

    public static string EscapeField(string? value)
    {
        var v = value ?? string.Empty;

        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            v = "'" + v;

        if (v.Contains('"') || v.Contains(',') || v.Contains('\n') || v.Contains('\r'))
            v = "\"" + v.Replace("\"", "\"\"") + "\"";

        return v;
    }
}

/// <summary>Row mappers shared by the export queries.</summary>
public static class ExportRows
{
    public static string[] PatientsHeader =>
    [
        "MedicalRecordNumber", "FirstName", "MiddleName", "LastName",
        "DateOfBirth", "Gender", "Phone", "Email",
        "NationalId", "BloodType", "IsActive", "CreatedAtUtc"
    ];

    public static string?[] PatientRow(Patient p) =>
    [
        p.MedicalRecordNumber,
        p.PersonName.FirstName,
        p.PersonName.MiddleName,
        p.PersonName.LastName,
        p.DateOfBirth.ToString("yyyy-MM-dd"),
        p.Gender.ToString(),
        p.ContactInfo.Phone,
        p.ContactInfo.Email,
        p.NationalId,
        p.BloodType.ToString(),
        p.IsActive ? "true" : "false",
        p.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss")
    ];

    public static string[] AppointmentsHeader =>
    [
        "AppointmentId", "PatientName", "PatientMRN", "DoctorName",
        "ScheduledAtUtc", "DurationMinutes", "Status", "VisitType", "ChiefComplaint"
    ];

    public static string?[] AppointmentRow(Appointment a) =>
    [
        a.Id.ToString(),
        a.Patient?.PersonName.FullName,
        a.Patient?.MedicalRecordNumber,
        a.Doctor?.PersonName.FullName,
        a.ScheduledAt.ToString("yyyy-MM-dd HH:mm:ss"),
        a.DurationMinutes.ToString(),
        a.Status.ToString(),
        a.VisitType.ToString(),
        a.ChiefComplaint
    ];
}
