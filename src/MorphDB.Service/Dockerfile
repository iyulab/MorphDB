# syntax=docker/dockerfile:1
ARG DOTNET_RUNTIME=mcr.microsoft.com/dotnet/aspnet:11.0

# Build stage
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Copy build configuration files
COPY Directory.Build.props ./
COPY Directory.Packages.props ./

# Copy project files for restore
COPY src/MorphDB.Core/MorphDB.Core.csproj src/MorphDB.Core/
COPY src/MorphDB.Npgsql/MorphDB.Npgsql.csproj src/MorphDB.Npgsql/
COPY src/MorphDB.Mcp/MorphDB.Mcp.csproj src/MorphDB.Mcp/
COPY src/MorphDB.Service/MorphDB.Service.csproj src/MorphDB.Service/

# Restore dependencies
RUN dotnet restore src/MorphDB.Service/MorphDB.Service.csproj

# Copy all source files
COPY src/ src/

# Build the application
WORKDIR /src/src/MorphDB.Service
RUN dotnet build -c Release -o /app/build

# Publish stage
FROM build AS publish
RUN dotnet publish -c Release -o /app/publish /p:UseAppHost=false

FROM ${DOTNET_RUNTIME} AS base

# What the image has to say about the parts it is made of, read from those parts (/licenses in the image).
FROM publish AS notices
ARG DOTNET_RUNTIME
ADD https://github.com/iyulab/dotnet-ci-actions.git#e776816570f8a0ced0e0be00b73e1cab23c223e3:image-notices /notices
COPY --from=base /var/lib/dpkg/status /base/status
COPY --from=base /usr/share/doc /base/doc
RUN dotnet run --file /notices/notices.cs MorphDB /app/publish/MorphDB.Service.deps.json /licenses "$DOTNET_RUNTIME" /base
COPY LICENSE /licenses/

# Runtime stage
FROM base AS final
WORKDIR /app

# The base image names itself in these labels, and an image that does not say otherwise is called "ubuntu".
LABEL org.opencontainers.image.title="MorphDB" \
      org.opencontainers.image.description="A relational database service on PostgreSQL whose tables can be declared and changed while it runs" \
      org.opencontainers.image.licenses="Apache-2.0"

# Copy published application
COPY --from=publish /app/publish .
COPY --from=notices /licenses /licenses

# Switch to built-in non-root user
USER $APP_UID

# Expose port
EXPOSE 8080

# Health check — the service probes itself. This image has no wget and no curl, and a healthcheck
# that assumes the base image's package set is a healthcheck that lies when that set changes.
HEALTHCHECK --interval=30s --timeout=10s --start-period=15s --retries=3 \
    CMD ["dotnet", "MorphDB.Service.dll", "--health-check"]

# Set environment variables
# The port by the setting the base image already uses (ASPNETCORE_HTTP_PORTS). Setting ASPNETCORE_URLS beside it makes
# the host warn on every start that it is overriding the first with the second; the healthcheck follows either.
ENV ASPNETCORE_HTTP_PORTS=8080
# The runtime image carries no GSSAPI library, so the Npgsql driver can never negotiate GSS encryption here; it used to
# find that out on every start and print `Cannot load library libgssapi_krb5.so.2`. Saying so once is the same
# behaviour without the noise. Override it (or the connection string's `Gss Encryption Mode`) in an image that adds the library.
ENV PGGSSENCMODE=disable
ENV ASPNETCORE_ENVIRONMENT=Production

# Entry point
ENTRYPOINT ["dotnet", "MorphDB.Service.dll"]
