# Stage 1: Build the application
# We use the .NET 8 SDK image which has all the tools to build our app
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Copy the .csproj file from its subfolder into a new subfolder in the container
# This step is crucial for Docker's layer caching to work effectively.
COPY ["SeroAISuite/SeroAISuite.csproj", "SeroAISuite/"]

# Run restore on the copied project file
RUN dotnet restore "SeroAISuite/SeroAISuite.csproj"

# Copy the rest of the application's source code from the subfolder
COPY ["SeroAISuite/", "SeroAISuite/"]
WORKDIR "/src/SeroAISuite"

# Publish the application to a folder named 'app/publish' in Release mode
RUN dotnet publish "SeroAISuite.csproj" -c Release -o /app/publish

# Stage 2: Create the final, smaller runtime image
# We use the ASP.NET runtime image, which is much smaller than the SDK image
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app

# Copy the published output from the build stage
COPY --from=build /app/publish .

# Expose port 8080. ASP.NET Core apps in containers listen on this port by default.
EXPOSE 8080

# The command that will be run when the container starts
ENTRYPOINT ["dotnet", "SeroAISuite.dll"]

# Copy the PDF file so it gets included in the published output
#COPY "SERO Whitepaper.pdf" .