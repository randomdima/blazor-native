# Blazor Native's build: the libraries, the sample apps and the tests; window, release, sdk (and its NativeAOT build),
# android; packages; the Chromium references.

CONFIG ?= Release
BUILD := build
VERSION := $(shell sed -n 's:.*<VersionPrefix>\(.*\)</VersionPrefix>.*:\1:p' Directory.Build.props)-$(shell sed -n 's:.*<VersionSuffix>\(.*\)</VersionSuffix>.*:\1:p' Directory.Build.props)

.PHONY: all build test window release sdk sdk-aot android pack ui-reference ui-reference-check perf clean

all: build

build:
	dotnet build BlazorNative.slnx -c $(CONFIG) --nologo -v q

# The engine's tests on stock .NET (UI-Engine-Plan.md §9): the docs' links, its layers, the vendored fonts, the
# reference set; the renderer's frames on lavapipe.
test:
	dotnet run --file tools/check-links.cs
	python3 -I engine/tools/gen-entities.py --check
	python3 -I engine/tools/gen-css-properties.py --check
	dotnet test tests/BlazorNative.Tests --nologo -v q

# A UI app in a window on this machine's desktop (Cross-Platform-Plan.md X1, X2): Wayland or X11 on Linux, Win32 on
# Windows. APP is its project's name (UiDemo, RazorSettings, RazorTasks, Settings, TaskList, HtmlView), ARGS its
# arguments: `make window APP=HtmlView ARGS="tests/reference/pages/08-states.html"`.
APP ?= UiDemo
ARGS ?=
# The folder of APP's project, wherever it is kept.
APP_DIR = $(patsubst %/,%,$(dir $(firstword $(shell find apps platforms -name $(APP).csproj -path '*/$(APP)/*'))))
window:
	dotnet run --project $(APP_DIR) -c $(CONFIG) -- $(ARGS)

# ReadyToRun for one RID (Performance-Plan.md P9): each assembly's code compiled ahead of time beside its IL, which the JIT
# still takes where the code cannot be used. An image is for its RID's OS only: another OS's runtime refuses to load it.
# The extra arguments let crossgen2 compile the framework's generics over the engine's types (List<T> of its structs) into
# the engine's images; the runtime checks each one's IL against the framework it runs on and falls back to the JIT if changed.
RID ?= linux-x64
READY_TO_RUN = -r $(RID) --self-contained false -p:PublishReadyToRun=true \
	"-p:PublishReadyToRunCrossgen2ExtraArgs=--opt-cross-module:*%3B--non-local-generics-module:*"
# A project's compiled images, removed before publishing: the SDK compiles again only for changed assemblies, not for
# changed arguments.
R2R_OBJ = $(BUILD)/obj/$(1)/Release/net11.0/$(RID)/R2R

# A UI app as customers get it (Cross-Platform-Plan.md §9): a framework-dependent build for RID (linux-x64 by default,
# win-x64 for Windows), ReadyToRun, without debug symbols, with its README ($(APP_DIR)/README.md) and the fonts' licence,
# zipped as build/release/<app>-<date>-<commit>-<rid>.zip. RID=any makes the one build, without ReadyToRun, that runs on
# Linux and Windows both.
RELEASE_NAME = $(shell echo $(APP) | tr A-Z a-z)-$(shell date +%Y-%m-%d)-$(shell git rev-parse --short HEAD)
RELEASE_RID_NAME = $(RELEASE_NAME)-$(RID)
release:
	rm -rf $(BUILD)/release/$(RELEASE_RID_NAME) $(BUILD)/release/$(RELEASE_RID_NAME).zip $(call R2R_OBJ,$(APP))
	dotnet publish $(APP_DIR) -c Release $(if $(filter any,$(RID)),,$(READY_TO_RUN)) -o $(BUILD)/release/$(RELEASE_RID_NAME) -p:DebugType=none -p:DebugSymbols=false -p:StaticWebAssetsEnabled=false
	cp $(APP_DIR)/README.md $(BUILD)/release/$(RELEASE_RID_NAME)/
	cd $(BUILD)/release && zip -qr $(RELEASE_RID_NAME).zip $(RELEASE_RID_NAME)
	@echo "release: $(BUILD)/release/$(RELEASE_RID_NAME).zip"

# The SDK as a zip for app developers without a package feed (framework/sdk/README.md): apps/UiDemo as a standalone
# project, with the assemblies and their XML docs, Vortice.Vulkan and the fonts in its lib/ beside an MSBuild import that
# references them; zipped as build/release/blazor-native-sdk-<date>-<commit>.zip. Doc-comment warnings stay warnings
# here: the other builds do not generate docs, so nothing else checks them.
SDK_NAME = blazor-native-sdk-$(shell date +%Y-%m-%d)-$(shell git rev-parse --short HEAD)
SDK_DIR = $(BUILD)/release/$(SDK_NAME)
SDK_NOWARN = BL0006%3BCS1591%3BCS1573%3BCS1734%3BCS0419%3BCS1574%3BCS1572%3BCS1570%3BCS1571%3BCS1580%3BCS1584%3BCS1587%3BCS1658
sdk:
	rm -rf $(SDK_DIR) $(SDK_DIR).zip $(BUILD)/sdk-publish
	dotnet publish apps/UiDemo -c Release -o $(BUILD)/sdk-publish --nologo -v q -p:DebugType=none -p:DebugSymbols=false \
		-p:StaticWebAssetsEnabled=false -p:GenerateDocumentationFile=true -p:TreatWarningsAsErrors=false "-p:NoWarn=$(SDK_NOWARN)"
	mkdir -p $(SDK_DIR)
	cp -r framework/sdk/. $(SDK_DIR)/
	mv $(SDK_DIR)/template/UiDemo.csproj.template $(SDK_DIR)/UiDemo.csproj
	rmdir $(SDK_DIR)/template
	cp $(BUILD)/sdk-publish/BlazorNative*.dll $(BUILD)/sdk-publish/BlazorNative*.xml $(BUILD)/sdk-publish/Vortice.Vulkan.dll $(SDK_DIR)/lib/
	cp -r $(BUILD)/sdk-publish/fonts $(SDK_DIR)/lib/
	cp apps/UiDemo/*.cs apps/UiDemo/*.razor $(SDK_DIR)/
	cd $(BUILD)/release && zip -qr $(SDK_NAME).zip $(SDK_NAME)
	@echo "sdk: $(SDK_DIR).zip"

# The SDK's project published NativeAOT for RID (linux-x64; NativeAOT compiles only for the OS it runs on), from a copy
# of it, as an app developer would: the executable, its fonts and uidemo's README, zipped as
# build/release/uidemo-<date>-<commit>-<rid>-aot.zip. Needs clang and zlib's headers (framework/sdk/README.md).
SDK_AOT_NAME = $(RELEASE_NAME)-$(RID)-aot
SDK_AOT_DIR = $(BUILD)/release/$(SDK_AOT_NAME)
sdk-aot: sdk
	rm -rf $(BUILD)/sdk-aot $(SDK_AOT_DIR) $(SDK_AOT_DIR).zip
	cp -r $(SDK_DIR) $(BUILD)/sdk-aot
	dotnet publish $(BUILD)/sdk-aot -c Release -r $(RID) -o $(BUILD)/sdk-aot/out --nologo -v q -p:DebugType=none -p:DebugSymbols=false
	mkdir -p $(SDK_AOT_DIR)
	cp $(BUILD)/sdk-aot/out/uidemo$(if $(findstring win,$(RID)),.exe) $(SDK_AOT_DIR)/
	cp -r $(BUILD)/sdk-aot/out/fonts $(SDK_AOT_DIR)/
	cp apps/UiDemo/README.md $(SDK_AOT_DIR)/
	cd $(BUILD)/release && zip -qr $(SDK_AOT_NAME).zip $(SDK_AOT_NAME)
	@echo "sdk-aot: $(SDK_AOT_DIR).zip"

# A UI app as an Android APK (platforms/android/AndroidHost): APP's project with the Android platform, the class library
# trimmed to what it uses, arm64, signed with this machine's debug key, as build/release/<app>-<date>-<commit>.apk. Needs
# the android workload and SDK.
ANDROID_HOME ?= $(HOME)/.local/share/android-sdk
android:
	dotnet build platforms/android/AndroidHost -c Release --nologo -v q -p:BlazorNativeApp=$(APP) -p:BlazorNativeAppProject=$(abspath $(APP_DIR))/$(APP).csproj -p:AndroidSdkDirectory=$(ANDROID_HOME)
	mkdir -p $(BUILD)/release
	cp $(BUILD)/bin/AndroidHost-$(APP)/Release/net11.0-android/android-arm64/net.blazornative.$(shell echo $(APP) | tr A-Z a-z)-Signed.apk $(BUILD)/release/$(RELEASE_NAME).apk
	@echo "android: $(BUILD)/release/$(RELEASE_NAME).apk"

# The packages, as $(BUILD)/packages/*.$(VERSION).nupkg: the libraries, and BlazorNative.Samples (the sample apps and
# reference pages, for runtimes that test themselves with them). A consumer adds $(BUILD)/packages as a package source.
# Packing a version again drops that version from the NuGet cache, so consumers restore the new contents.
NUGET_PACKAGES ?= $(HOME)/.nuget/packages
pack:
	rm -f $(BUILD)/packages/*.$(VERSION).nupkg
	dotnet pack BlazorNative.slnx -c Release --nologo -v q
	for p in $(BUILD)/packages/*.$(VERSION).nupkg; do \
		id=$$(basename $$p .$(VERSION).nupkg | tr A-Z a-z); rm -rf $(NUGET_PACKAGES)/$$id/$(VERSION); \
	done
	@ls $(BUILD)/packages/*.$(VERSION).nupkg

# The engine's Chromium references (tests/reference/expected): screenshots and geometry of tests/reference/pages,
# rendered with the vendored fonts only. Run on purpose (PAGES="02-text" for some) and look at them before committing;
# the check renders again and reports drift, as after a Chromium update. Some pages are rendered at device pixel ratios
# too (HiDPI-Plan.md H1, NAME@R.*); RATIO="2 1.5" limits a run to those ratios (1: the plain references).
PAGES ?=
RATIO ?=
ui-reference:
	dotnet run --file tools/ui-reference.cs -- references $(PAGES) $(foreach r,$(RATIO),--ratio $(r))

ui-reference-check:
	dotnet run --file tools/ui-reference.cs -- check $(PAGES) $(foreach r,$(RATIO),--ratio $(r))

# The Performance plan's measurements (Performance-Plan.md P0), off screen on lavapipe at 1280x800, in Release, by the
# benches in tests/perf: the U1 spike's page (2,852 elements) with pagebench's steady frames and its changes on body and
# on a leaf (section#p4), then rowsbench's 1,000-row bench, one row's text changed in its list at 10,000 rows with the
# frame (P13), and UiDemo's pointer scenario at 10,000 and 100,000 arrows by pure CSS and by inline styles, each move split
# by stage (P17); each stage's time, bytes and counters; last, htmlview's cold first frame again as a release has it,
# ReadyToRun (P9). Printed and kept as .tmp/perf/<time>-<commit>.txt.
# Times move ±15% between runs (Engineering-Notes.md); bytes are exact. The engine's diagnostics are on for every run
# (PerformanceDiagnostics); PERF_DIAGNOSTICS=0 measures the same runs without them, for an A/B of their cost.
PERF_DIR := .tmp/perf
PERF_OFFSCREEN = --offscreen --size 1280x800 --device llvmpipe
PERF_PAGE = $(PERF_DIR)/spike-page.html $(PERF_OFFSCREEN)
PERF_ROWS = $(PERF_DIR)/rows-10000.html $(PERF_OFFSCREEN)
PERF_PAGEBENCH = dotnet run --project tests/perf/PageBench -c Release --no-build --
PERF_READY_TO_RUN := $(BUILD)/perf/htmlview-$(RID)
perf: SHELL := /bin/bash
PERF_DIAGNOSTICS ?= 1
perf: export BLAZOR_NATIVE_DIAGNOSTICS = $(PERF_DIAGNOSTICS)
perf:
	dotnet build BlazorNative.slnx -c Release --nologo -v q
	dotnet build tests/spikes/u1-html/HtmlSpike -c Release --nologo -v q
	rm -rf $(call R2R_OBJ,HtmlView)
	dotnet publish apps/HtmlView -c Release $(READY_TO_RUN) -o $(PERF_READY_TO_RUN) --nologo -v q
	mkdir -p $(PERF_DIR)
	dotnet run --project tests/spikes/u1-html/HtmlSpike -c Release --no-build -- 4 1 page $(PERF_DIR)/spike-page.html
	dotnet run --project tests/perf/RowsBench -c Release --no-build -- --page 10000 $(PERF_DIR)/rows-10000.html
	set -o pipefail; run=$(PERF_DIR)/$$(date +%Y%m%d-%H%M%S)-$$(git describe --always --dirty).txt; \
	{ $(PERF_PAGEBENCH) $(PERF_PAGE) --frames 200 --changes 50 && $(PERF_PAGEBENCH) $(PERF_PAGE) --changes 50 --target p4 \
		&& dotnet run --project tests/perf/RowsBench -c Release --no-build -- 200 \
		&& $(PERF_PAGEBENCH) $(PERF_ROWS) --changes 50 --target row \
		&& dotnet run --project tests/perf/PointerBench -c Release --no-build -- 10 \
		&& echo "htmlview, ReadyToRun ($(RID)):" && dotnet $(PERF_READY_TO_RUN)/htmlview.dll $(PERF_PAGE); } 2>&1 | grep -v '^WARNING: radv' | tee $$run && \
	echo "perf: $$run"

clean:
	rm -rf $(BUILD)
