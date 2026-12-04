# Build and Deployment Boundary

**Status:** Design decision record. The development environment has not yet been selected or installed.

## 1. Separate development from production

The development workstation and the Windows Server 2025 production host have different responsibilities.

### Development workstation

The workstation is used for:

- editing source code;
- compiling and publishing the application;
- running unit and integration tests;
- debugging in a non-production environment;
- preparing versioned release artifacts.

Visual Studio and the .NET SDK belong on the development workstation. The choice of IDE does not change the application's runtime architecture.

### Production host

The production host runs only the published Orchestrator application and its required runtime dependencies.

- Do not install Visual Studio on the production server.
- Do not install the .NET SDK on the production server.
- Do not install or start the Orchestrator Windows service during development.
- Do not change existing production services as part of a build or test.
- Runtime installation, service installation, configuration, permissions, and activation are separate deployment operations requiring explicit authorization.

## 2. Target framework and SDK

The proposed application target is .NET 10 LTS. The SDK is required on the development workstation to build and test the project.

The exact SDK patch version must be recorded when the development environment is verified. Pin the SDK through a repository-level `global.json` once the selected SDK is known; do not invent a version in advance.

The production server does not need the SDK. It needs a compatible .NET runtime only if the chosen release is framework-dependent.

## 3. Publish model — decision still open

Two supported deployment models will be evaluated before the first production release:

| Model | Production prerequisites | Trade-off |
|---|---|---|
| Framework-dependent | Compatible .NET 10 runtime installed on the server | Smaller application package; runtime lifecycle is managed separately |
| Self-contained | No separately installed .NET runtime required for the application | Larger package; runtime security updates require republishing the application |

The final choice must account for patch management, rollback, package size, and the server's change-control requirements. No runtime will be installed on the production host until the user explicitly approves the deployment plan.

## 4. Build and release gates

A release artifact is eligible for deployment only after:

1. a clean build from the committed repository state;
2. all automated tests pass;
3. static analysis reports are reviewed;
4. configuration validation is tested using sample data only;
5. secrets scanning confirms that no real token, password, or connection secret is present;
6. the artifact version and source commit are recorded;
7. deployment and rollback instructions are prepared.

A successful build is not permission to install, register, start, or enable recovery for the Windows service.

## 5. Current decisions and open items

**Decided:**
- Keep the IDE and SDK on the separate development workstation.
- Keep the production server free of Visual Studio and the .NET SDK.
- Use .NET 10 LTS as the proposed target framework.
- Keep deployment separate from development and require explicit approval.

**Open:**
- Verify the selected Visual Studio edition and version.
- Verify the installed .NET 10 SDK on the development workstation.
- Pin the exact SDK version in `global.json`.
- Choose framework-dependent or self-contained publishing.
- Confirm the production runtime prerequisites only after the publish model is selected.
