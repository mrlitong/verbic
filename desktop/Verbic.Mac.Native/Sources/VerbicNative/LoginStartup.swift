import ServiceManagement

@_cdecl("verbic_login_status")
public func verbic_login_status() -> Int32 {
    Int32(SMAppService.mainApp.status.rawValue)
}

@_cdecl("verbic_login_change")
public func verbic_login_change(_ enabled: Int32) -> Int32 {
    let service = SMAppService.mainApp
    // User consent must be restored in System Settings, never by unregister/register.
    if enabled != 0 && service.status == .requiresApproval { return 0 }
    if enabled != 0 && service.status == .enabled { return 0 }
    if enabled == 0 && service.status == .notRegistered { return 0 }
    do {
        if enabled != 0 { try service.register() } else { try service.unregister() }
        return 0
    } catch {
        // Registration may have succeeded but require consent; the caller reads status again.
        return service.status == .requiresApproval && enabled != 0 ? 0 : -1
    }
}

@_cdecl("verbic_login_open_settings")
public func verbic_login_open_settings() {
    SMAppService.openSystemSettingsLoginItems()
}
