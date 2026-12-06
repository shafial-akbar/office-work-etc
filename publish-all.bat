@echo off
echo ==========================================
echo Publishing All 3 ETC Projects...
echo ==========================================

dotnet publish "ETCGatewayAPI\ETCGatewayAPI.csproj" -c Release -o "D:\asp publish\ETC\ETCGatewayAPI"
if %errorlevel% neq 0 goto error

dotnet publish "EtcMwApi\EtcMwApi.csproj" -c Release -o "D:\asp publish\ETC\EtcMwApi"
if %errorlevel% neq 0 goto error

dotnet publish "ETCAdminUI\ETCAdminUI.csproj" -c Release -o "D:\asp publish\ETC\ETCAdminUI"
if %errorlevel% neq 0 goto error

echo ==========================================
echo All 3 projects published successfully!
echo ==========================================
pause
exit /b 0

:error
echo Publish failed! Check the error message above.
pause
exit /b 1