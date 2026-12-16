# Platform service

Part of the [Building Intelligence Engine](https://github.com/AntonGjoka-coder/building-intelligence-engine), which runs every service together (Docker Compose, the
end-to-end tests and the shared contracts). This repository builds, tests and ships this one service on its own.

```bash
dotnet test BuildingEngine.Platform.slnx
dotnet run --project src/BuildingEngine.Platform   # http://localhost:5100
docker build -t building-engine-platform .
```

The tests need PostgreSQL: set `ENGINE_TEST_DB` to a server connection string (see the test project's `TestDatabase.cs`).

