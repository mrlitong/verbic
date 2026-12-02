#import <AppKit/AppKit.h>
#import <Sparkle/SUInstallerLauncher+Private.h>
#include <sys/file.h>
#include <sys/event.h>
#include <unistd.h>

static void serviceUI(void) {
    NSDate *until = [NSDate dateWithTimeIntervalSinceNow:0.1];
    NSEvent *event = [NSApp nextEventMatchingMask:NSEventMaskAny untilDate:until inMode:NSDefaultRunLoopMode dequeue:YES];
    if (event) [NSApp sendEvent:event]; else if (!NSApp) [NSThread sleepForTimeInterval:0.1];
}
int main(int argc, char **argv) {
    @autoreleasepool {
        if (argc == 3 && !strcmp(argv[1], "--can-install")) {
            NSURL *bundle = [NSURL fileURLWithPath:@(argv[2])];
            NSNumber *readOnly;
            if (![bundle getResourceValue:&readOnly forKey:NSURLVolumeIsReadOnlyKey error:nil] || readOnly.boolValue) return 1;
            return SPUSystemNeedsAuthorizationAccessForBundlePath(bundle.path) ? 1 : 0;
        }
        if (argc != 9) return 2;
        NSString *app = @(argv[1]), *feed = @(argv[2]), *version = @(argv[3]);
        pid_t parent = (pid_t)atoi(argv[5]);
        int queue = kqueue();
        struct kevent watch;
        EV_SET(&watch, parent, EVFILT_PROC, EV_ADD | EV_ONESHOT, NOTE_EXIT, 0, NULL);
        if (queue < 0 || kevent(queue, &watch, 1, NULL, 0, NULL) != 0) return 3;
        BOOL quiet = !strcmp(argv[6], "tray");
        int lock = open(argv[4], O_RDWR | O_CREAT | O_CLOEXEC, 0600);
        if (lock < 0 || flock(lock, LOCK_EX | LOCK_NB) || SPUSystemNeedsAuthorizationAccessForBundlePath(app)) return 3;
        NSWindow *window = nil;
        if (!quiet) {
            [NSApplication sharedApplication];
            [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
            BOOL dark = !strcmp(argv[8], "dark");
            window = [[NSPanel alloc] initWithContentRect:NSMakeRect(0, 0, 354, 98)
                styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskNonactivatingPanel
                backing:NSBackingStoreBuffered defer:NO];
            window.appearance = [NSAppearance appearanceNamed:dark ? NSAppearanceNameDarkAqua : NSAppearanceNameAqua];
            window.title = @"琢言";
            window.backgroundColor = dark ? [NSColor colorWithSRGBRed:0.063 green:0.075 blue:0.094 alpha:1] :
                [NSColor colorWithSRGBRed:0.973 green:0.980 blue:0.988 alpha:1];
            NSImageView *icon = [[NSImageView alloc] initWithFrame:NSMakeRect(22, 23, 52, 52)];
            icon.image = [[NSImage alloc] initWithContentsOfFile:[app stringByAppendingPathComponent:@"Contents/Resources/verbic.icns"]];
            icon.imageScaling = NSImageScaleProportionallyUpOrDown;
            NSTextField *label = [NSTextField labelWithString:@(argv[7])];
            label.font = [NSFont systemFontOfSize:16 weight:NSFontWeightSemibold];
            label.frame = NSMakeRect(89, 49, 242, 23);
            NSProgressIndicator *bar = [[NSProgressIndicator alloc] initWithFrame:NSMakeRect(89, 27, 242, 12)];
            bar.style = NSProgressIndicatorStyleBar; bar.indeterminate = YES;
            bar.appearance = window.appearance;
            [window.contentView addSubview:icon]; [window.contentView addSubview:label]; [window.contentView addSubview:bar];
            [window center]; [window orderFrontRegardless]; [bar startAnimation:nil];
        }
        NSTask *cli = [[NSTask alloc] init];
        cli.executableURL = [NSURL fileURLWithPath:[app stringByAppendingPathComponent:@"Contents/MacOS/sparkle-cli"]];
        cli.arguments = @[@"--check-immediately", @"--defer-install", @"--feed-url", feed, @"--user-agent-name", @"Verbic", app];
        cli.standardOutput = [NSFileHandle fileHandleWithNullDevice];
        NSError *error = nil;
        if (![cli launchAndReturnError:&error]) return 4;
        while (cli.running) serviceUI();
        if (cli.terminationStatus != 0) return 5;
        puts("READY"); fflush(stdout);
        char reply[16];
        if (!fgets(reply, sizeof(reply), stdin) || strcmp(reply, "APPLY\n")) return 6;
        NSDate *deadline = [NSDate dateWithTimeIntervalSinceNow:90];
        struct timespec immediate = {0, 0};
        int exited;
        while ((exited = kevent(queue, NULL, 0, &watch, 1, &immediate)) == 0 && deadline.timeIntervalSinceNow > 0)
            serviceUI();
        close(queue);
        if (exited < 1) return 7;
        NSString *plist = [app stringByAppendingPathComponent:@"Contents/Info.plist"];
        while (![[NSDictionary dictionaryWithContentsOfFile:plist][@"CFBundleShortVersionString"] isEqual:version] && deadline.timeIntervalSinceNow > 0) serviceUI();
        [window orderOut:nil];
        close(lock);
        NSWorkspaceOpenConfiguration *cfg = [NSWorkspaceOpenConfiguration configuration];
        // LaunchServices may otherwise send a reopen Apple Event to this AppKit
        // progress helper inside the same bundle instead of starting the new executable.
        cfg.createsNewApplicationInstance = YES;
        cfg.activates = !quiet; cfg.arguments = quiet ? @[@"--tray"] : @[];
        __block BOOL completed = NO, opened = NO;
        [NSWorkspace.sharedWorkspace openApplicationAtURL:[NSURL fileURLWithPath:app] configuration:cfg completionHandler:^(NSRunningApplication *running, NSError *failure) {
            dispatch_async(dispatch_get_main_queue(), ^{
                opened = running != nil && running.processIdentifier != getpid() && failure == nil;
                completed = YES;
            });
        }];
        while (!completed) [[NSRunLoop currentRunLoop] runUntilDate:[NSDate dateWithTimeIntervalSinceNow:0.1]];
        return opened ? 0 : 8;
    }
}
