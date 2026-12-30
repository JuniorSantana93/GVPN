# GVPN

Cliente de VPN para Windows com interface WebView2 e integração com uma conta Proton VPN.

> **Projeto comunitário e independente.** GVPN não é afiliado, endossado nem mantido pela Proton AG. A autenticação e a obtenção de configurações usam uma integração C# mantida neste projeto, baseada nas APIs usadas pelo cliente Proton para Windows. Mudanças nos serviços da Proton podem exigir atualizações do GVPN. Consulte [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## Recursos

- Login Proton e lista de servidores conforme o plano confirmado pela conta.
- Modo convidado para carregar e conectar aos servidores WireGuard disponíveis sem usar credenciais Proton.
- No modo convidado, o ping é medido do computador ao endpoint TCP primário do servidor; cidades são estimativas de geolocalização do IP e aparecem conforme o cache é preenchido.
- Na lista Proton, a carga usa o percentual informado pela API: verde de 1% a 75%, amarelo de 76% a 90% e vermelho de 91% a 100% (sobrecarga alta). Se a API não enviar um valor válido, o GVPN mostra “N/D” em vez de assumir 0%.
- A lista de convidados não exibe carga porque o catálogo não oferece uma métrica verificável; o campo weight não é tratado como porcentagem de uso.
- Verificação de segurança (captcha) da Proton exibida dentro do GVPN em uma janela WebView2 própria, quando solicitada durante o login.
- Conexão WireGuard via WireSock, com validação de conectividade do túnel e monitoramento de falhas.
- Split tunneling por aplicativo.
- IPv6 mantido ativo no Windows.
- Interface responsiva em português, construída em HTML e WebView2.
- Perfil compartilhado do WebView2 armazenado em `%LOCALAPPDATA%\GVPN\WebView2`, usado pela interface e pela janela de verificação de segurança.
- Verificação de novas versões pelo GitHub ao iniciar, com consulta manual em Configurações.

As novidades e correções de cada versão são publicadas nas [Releases do GitHub](../../releases) e reunidas no [CHANGELOG.md](CHANGELOG.md).

## Requisitos

- Windows 10 ou 11 de 64 bits.
- Microsoft Edge WebView2 Runtime Evergreen instalado.
- Uma conta Proton VPN válida.
- Privilégios administrativos do Windows para criar e gerenciar o túnel VPN.
- O GVPN oferece instalar o WireSock SDK oficial pelo WinGet quando ele não está presente. É necessária conexão à internet, WinGet disponível e confirmação dos termos/licença do fornecedor. A licença gratuita do SDK é limitada a uso não comercial.
- Se a instalação do WireSock for recusada ou não estiver disponível, Split Tunneling exige instalação manual do WireSock SDK. Para conexão completa sem WireSock, o cliente oficial do WireGuard é necessário.

O executável publicado é self-contained para o .NET, mas o Runtime Evergreen do WebView2 é instalado e atualizado separadamente pelo Windows/Edge.

Na primeira conexão sem WireSock, o GVPN pergunta se pode instalar `NTKERNEL.WireSockVPNClientCLI` pelo WinGet. O instalador oficial é executado fora do GVPN e os termos do pacote devem ser aceitos pelo usuário. O SDK e seus drivers não são empacotados nem redistribuídos pelo projeto.

## Obter o aplicativo

Baixe `GVPN.exe` na página [Releases](../../releases/latest). O app é distribuído como um único executável. Os dados da sessão e do aplicativo ficam em `%LOCALAPPDATA%\GVPN`.

## Código-fonte

O código atual está disponível diretamente nos arquivos deste repositório. Para baixar o código-fonte da versão 2.0.0, use o arquivo [Source code (zip)](https://github.com/JuniorSantana93/GVPN/archive/refs/tags/v2.0.0.zip) gerado pelo GitHub a partir da tag da versão.

## Compilar

Instale o .NET SDK 8 em um computador Windows x64 e publique o aplicativo:

   ```powershell
   dotnet publish .\GVPN.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishReadyToRun=true -o .\publish
   ```

O resultado `publish/GVPN.exe` contém a interface e as dependências .NET. O Runtime Evergreen do WebView2 continua sendo um requisito externo.

## Publicar uma versão

Ao atualizar a versão em `GVPN.csproj` e enviar o commit para `main`, o workflow [`.github/workflows/release.yml`](.github/workflows/release.yml) cria a tag e a release automaticamente. Também aceita tags enviadas manualmente. Antes de publicar, verifica se a versão Proton registrada em `PROTON_CLIENT_VERSION` corresponde às versões declaradas na integração C# e à release oficial upstream. Cada versão precisa ter uma seção própria no `CHANGELOG.md`; o workflow usa essa seção como descrição da release e não publica uma versão sem notas.

O workflow [`.github/workflows/check-proton-version.yml`](.github/workflows/check-proton-version.yml) consulta diariamente a versão oficial. Quando detectar uma versão nova, atualiza os identificadores de versão enviados pela integração C#, incrementa o patch do GVPN, registra as novidades no `CHANGELOG.md`, publica o executável e cria uma release com essas notas. Se a fonte estiver indisponível ou retornar dados inválidos, não altera o projeto nem publica uma versão.

## Aviso de segurança e privacidade

As credenciais Proton são enviadas diretamente aos serviços da Proton para autenticação; a sessão salva é protegida pelo Windows DPAPI. No modo convidado, o GVPN registra um identificador anônimo persistente em `%LOCALAPPDATA%\GVPN\device-anon-guid.txt` e mantém os tokens temporários do serviço convidado apenas em memória. Para estimar a cidade, consulta os IPs públicos dos servidores convidados à [FreeIPAPI](https://app.freeipapi.com/docs/api-reference/get-ip-info); as cidades podem ser aproximadas e o resultado fica em cache em `%LOCALAPPDATA%\GVPN\guest-server-city-cache.json`. O perfil WireGuard temporário também fica nessa pasta e é apagado ao desconectar. O GVPN não opera um serviço próprio de VPN: cada modo usa a infraestrutura do respectivo provedor. Revise o código e os avisos de terceiros antes de usar ou redistribuir.
