# Platform service

Part of the [Building Intelligence Engine](https://github.com/AntonGjoka-coder/building-intelligence-engine), which runs every service together (Docker Compose, the
end-to-end tests and the shared contracts). This repository builds, tests and ships this one service on its own.

The builder's materials are kept with the plan: a wall's layers (`build`, left face to right, adding up to its thickness)
and an opening's `material` go with `PUT /api/v1/plans/{id}/walls`; each room's floor and ceiling layers with
`PUT /api/v1/plans/{id}/room-builds`, answered as `roomBuilds`. Later edits keep them; a new scale reads the plan from the
start and drops them with the other edits.

```bash
dotnet test BuildingEngine.Platform.slnx
dotnet run --project src/BuildingEngine.Platform   # http://localhost:5100
docker build -t building-engine-platform .
```

The tests need PostgreSQL: set `ENGINE_TEST_DB` to a server connection string (see the test project's `TestDatabase.cs`).

