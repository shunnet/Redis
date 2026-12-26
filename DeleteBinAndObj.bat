@echo off
setlocal EnableExtensions DisableDelayedExpansion
pushd "%~dp0" || exit /b 1
if not exist "Redis.slnx" goto :failed

rem Check both projects before deleting anything. Never follow a redirected project or build directory.
for %%P in (Snet.Redis Snet.Redis.Samples) do (
    if not exist "%%P\%%P.csproj" goto :failed
    for %%D in ("%%P" "%%P\bin" "%%P\obj") do if exist "%%~D\" (
        set "attributes=%%~aD"
        call :checkDirectory || goto :failed
    )
)

rem Use only these four paths relative to the verified solution directory.
for %%P in (Snet.Redis Snet.Redis.Samples) do (
    for %%D in (bin obj) do if exist "%%P\%%D\" (
        echo Cleaning %%P\%%D
        rmdir /s /q "%%P\%%D" || goto :failed
    )
)
popd
exit /b 0

:checkDirectory
if not defined attributes exit /b 1
if not "%attributes:l=%"=="%attributes%" exit /b 1
exit /b 0

:failed
echo Cleanup stopped. Check the solution, directory links and file permissions. 1>&2
popd
exit /b 1
