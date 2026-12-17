SHELL := powershell.exe
.SHELLFLAGS := -NoProfile -Command

PROJECT := StageManager/StageManager.csproj
SOLUTION := StageManager.sln
EXE := StageManager/bin/Debug/net8.0-windows/StageManager.exe
ARTIFACTS := Artifacts

.DEFAULT_GOAL := help
.PHONY: help restore build release run publish clean tag

help: ## Show available targets
	@Select-String -Path $(MAKEFILE_LIST) -Pattern '^[a-z]+:.*## ' | ForEach-Object { $$_.Line -replace ':.*## ', "`t" }

restore: ## Restore NuGet packages
	dotnet restore $(SOLUTION)

build: ## Debug build
	dotnet build $(SOLUTION) --configuration Debug

release: ## Release build
	dotnet build $(SOLUTION) --configuration Release

run: build ## Build and start the app (quit a running instance first)
	Start-Process $(EXE)

publish: ## Self-contained single-file exe in ./Artifacts (same as CI)
	dotnet publish $(PROJECT) --configuration Release --runtime win-x64 --self-contained --output $(ARTIFACTS) -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true

clean: ## Remove build output and ./Artifacts
	dotnet clean $(SOLUTION)
	Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $(ARTIFACTS)

tag: ## Push a release tag that triggers the release workflow: make tag VERSION=1.0.2
	if (-not '$(VERSION)') { throw 'VERSION is required, e.g. make tag VERSION=1.0.2' }
	git tag v$(VERSION)
	git push origin v$(VERSION)
