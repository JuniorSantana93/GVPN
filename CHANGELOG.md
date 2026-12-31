# Histórico de versões

## 2.0.0 — 29 de dezembro de 2026

- Nas listas Proton e Convidado, países e servidores agora aparecem em português brasileiro.
- O filtro das duas listas passa a se chamar “Filtrar por país” e mostra os países em português brasileiro.
- Cada servidor exibe a bandeira correspondente ao código de país do catálogo.
- A ordenação por região foi removida; continuam disponíveis ordem alfabética e menor ping.
- A animação de atualização permanece ativa enquanto catálogo e pings terminam de carregar.
- Adiciona a opção de conexão automática ao iniciar, usando o último servidor selecionado e mantendo preferências separadas para Proton e Convidado.
- Alinha os valores de ping ao cabeçalho da coluna nas listas Proton e Convidado.
- Após desconectar no modo Convidado, mantém a interface no estado de VPN desconectada mesmo quando a API não confirma a remoção do peer.
- Renova os tokens anônimos do modo Convidado ao trocar de servidor ou atualizar a lista, evitando falhas HTTP 401; erros de atualização agora são informados na interface.
- Atualiza a assinatura do servidor escolhido antes de gerar o perfil convidado e renova a sessão anônima em respostas HTTP 400 ou 401.
- Repete automaticamente até três vezes as chamadas de rede interrompidas durante a troca de servidor e mantém as mensagens de erro do modo Convidado em português brasileiro.
- No cartão de VPN conectada, exibe somente o nome principal do servidor e o número, sem acrescentar a cidade.
- Corrige o fluxo de login Proton para enviar a intenção de autenticação, interpretar o escopo e preservar a sessão temporária durante o código 2FA.
- Full Changelog: https://github.com/JuniorSantana93/GVPN/compare/v1.1.9...v2.0.0

## 1.1.9 — 3 de dezembro de 2026

- Integração Proton em C#: autenticação, sessão, consulta de servidores e geração de perfis sem o helper Go `proton-confgen.exe`.
- Identificadores do cliente Proton alinhados à versão oficial 5.1.10.
- Latência medida a partir da conexão e da rota local, exibida junto à lista de servidores.
- Preferências de ordenação e região preservadas; opções de região em ordem alfabética.
- Teste de até três endpoints WireGuard com limites de tempo para reduzir esperas em rotas que falham.
- Inicialização da interface, recuperação do WebView2, encerramento do WireSock e opção de fechar para a bandeja ajustados.
- Animação contínua no ícone do botão Atualizar durante a atualização da lista.
- Confirmação para instalar o WireSock redesenhada com o estilo visual do GVPN, mantendo claros os detalhes do WinGet e da licença.
- Verificação de segurança (captcha) da Proton exibida dentro do GVPN em uma janela própria com WebView2, no mesmo layout do cliente oficial, com mensagens em português e repetição apenas da solicitação que exigiu a verificação.
- Janela de verificação de segurança com a paleta do GVPN: fundo azul-escuro, borda discreta e botão principal com o mesmo gradiente verde do botão Iniciar Sessão.
- O botão Sair encerra a sessão e mantém as credenciais salvas para preencher a tela de login, sem fazer login automático na próxima abertura.
- Corrige a desconexão quando a conexão usa um endpoint WireGuard alternativo e confirma que o serviço parou antes de informar que a VPN foi desconectada.
- Limpa perfis WireGuard e arquivos temporários gerados após falhas, logout e desconexão.
- Preserva os perfis dos endpoints restantes durante as tentativas de fallback e limpa os arquivos após concluir a conexão.
- Compartilha um único perfil de dados do WebView2 entre a interface e a verificação de segurança da Proton, removendo o perfil separado antigo do CAPTCHA.

## 1.1.8 — 30 de novembro de 2026

- Atualiza o cliente Proton usado pelo helper `proton-confgen` para a versão 4.20.0, incluindo os identificadores de versão e o User-Agent enviados às APIs.
- Atualiza a versão do GVPN de 1.1.7 para 1.1.8.
- Esta versão ainda distribuía o helper Go; a migração para C# e a remoção do helper vieram na versão 1.1.9.
- [Ver diferenças desde a versão 1.1.7](https://github.com/JuniorSantana93/GVPN/compare/v1.1.7...v1.1.8).

O GVPN é um projeto comunitário independente e não é afiliado à Proton AG. Mudanças nos serviços Proton podem exigir ajustes futuros na integração.
