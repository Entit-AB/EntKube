# The autoscaler's interface

`externalgrpc.proto` is the Kubernetes cluster autoscaler's description of how it calls an
outside provider. It is upstream's file, with one line added: the C# namespace.

The C# made from it is in `Generated/` and is checked in. It is not made again when
EntKube is built. The tool that makes it (`protoc`, from Grpc.Tools 2.71.0) crashed on the
arm64 runner (exit 139) and stopped the arm64 image from being built, so the build no
longer runs it.

## When the description changes

A test (`AutoscalerInterfaceCodeTests`) fails when `externalgrpc.proto` is changed without
the code being made again. To make it again, on a machine where `protoc` runs (the build
box does):

1. Put this back into `src/EntKube.Web/EntKube.Web.csproj`, for the one build:

   ```xml
   <ItemGroup>
     <Protobuf Include="Services/BareMetal/Protos/externalgrpc.proto" GrpcServices="Both" />
   </ItemGroup>
   ```

2. Move the two files out of `Generated/`, so that the classes are not there twice, and
   build `src/EntKube.Web`.
3. Copy `Externalgrpc.cs` and `ExternalgrpcGrpc.cs` from
   `src/EntKube.Web/obj/Debug/net10.0/Services/BareMetal/Protos/` into `Generated/`.
4. Take the `Protobuf` item out again, and write the description's new SHA-256 into the test.
