using System.Buffers.Binary;
using System.IO;
using Xunit;

namespace DroidBridge.Media.Tests;

public sealed class VirtualCameraSetupTests
{
    [Fact]
    public void Shared_diagnostic_keeps_native_hresult_without_exception_messages()
    {
        var error = new InvalidOperationException(@"C:\Users\PrivateUser\outer",
            new System.Runtime.InteropServices.COMException("USB_SERIAL_1234", unchecked((int)0x80070005)));

        var shareable = VirtualCameraDiagnostics.FormatFailure(error, shareable: true);
        Assert.Contains("0x80070005", shareable);
        Assert.DoesNotContain("PrivateUser", shareable);
        Assert.DoesNotContain("USB_SERIAL_1234", shareable);
        Assert.Contains("PrivateUser", VirtualCameraDiagnostics.FormatFailure(error, shareable: false));
    }

    private static readonly string Original = Path.Combine(Path.GetTempPath(), "old", VirtualCameraRegistration.HostFileName);
    private static readonly string Replacement = Path.Combine(Path.GetTempPath(), "new", VirtualCameraRegistration.HostFileName);

    [Fact]
    public void Upgrade_requires_repair_and_old_package_cannot_uninstall_new_source()
    {
        var old = VirtualCameraRegistration.ForHost(Original);
        Assert.Throws<InvalidOperationException>(() => old.Plan(VirtualCameraSetupAction.Install, Replacement));

        var upgraded = old.Plan(VirtualCameraSetupAction.Repair, Replacement);
        Assert.Equal(Replacement, upgraded.HostPath);
        Assert.Throws<InvalidOperationException>(() => upgraded.Plan(VirtualCameraSetupAction.Uninstall, Original));
        Assert.Empty(upgraded.Plan(VirtualCameraSetupAction.Uninstall, Replacement).Keys);
        Assert.True(upgraded.Plan(VirtualCameraSetupAction.Repair, Original).Matches(old));
    }

    [Fact]
    public void Repairs_partial_registration_but_refuses_foreign_values()
    {
        var registration = VirtualCameraRegistration.ForHost(Original);
        var server = registration.Keys.Values.Single(values => values.ContainsKey("ThreadingModel"));
        server.Remove("ThreadingModel");
        Assert.True(registration.Plan(VirtualCameraSetupAction.Repair, Replacement)
            .Matches(VirtualCameraRegistration.ForHost(Replacement)));

        server["ThreadingModel"] = "Apartment";
        Assert.Throws<InvalidOperationException>(() => registration.Plan(VirtualCameraSetupAction.Repair, Replacement));
        Assert.Throws<InvalidOperationException>(() => registration.Plan(VirtualCameraSetupAction.Uninstall, Original));
    }

    [Fact]
    public void Failed_change_restores_previous_registration()
    {
        var original = VirtualCameraRegistration.ForHost(Original);
        var current = original;
        var calls = 0;
        var error = Assert.Throws<InvalidOperationException>(() => VirtualCameraRegistration.Change(
            VirtualCameraSetupAction.Repair, Replacement, () => current, (_, desired) =>
            {
                current = desired;
                if (++calls == 1) throw new IOException("Injected failure");
            }));

        Assert.Contains("原注册键值已恢复", error.Message);
        Assert.True(current.Matches(original));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Failed_change_does_not_overwrite_an_independent_registration()
    {
        var current = VirtualCameraRegistration.ForHost(Original);
        var other = VirtualCameraRegistration.ForHost(Path.Combine(Path.GetTempPath(), "other", VirtualCameraRegistration.HostFileName));
        var calls = 0;
        Assert.Throws<AggregateException>(() => VirtualCameraRegistration.Change(
            VirtualCameraSetupAction.Repair, Replacement, () => current, (_, _) =>
            {
                calls++;
                current = other;
                throw new IOException("Injected failure");
            }));

        Assert.Same(other, current);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Shared_frame_diagnostics_reject_invalid_dimensions_stride_and_short_file()
    {
        var header = new byte[24];
        "DCV1"u8.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 1280);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), 720);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 1280);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), 42);
        const int length = 64 + 1280 * 720 * 3 / 2;
        Assert.Equal(42, VirtualCameraDiagnostics.ParseSequence(header, length));
        Assert.Throws<InvalidDataException>(() => VirtualCameraDiagnostics.ParseSequence(header, length - 1));
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), 1288);
        Assert.Throws<InvalidDataException>(() => VirtualCameraDiagnostics.ParseSequence(header, length));
    }
}
